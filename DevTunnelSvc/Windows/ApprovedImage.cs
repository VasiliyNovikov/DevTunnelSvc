using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;

namespace DevTunnelSvc.Platform;

// Keep the reviewed executable locked for the full grant, including when the tunnel is stopped.
internal sealed class ApprovedImage : IDisposable
{
    private readonly FileStream file;
    private static readonly SecurityIdentifier Installer = (SecurityIdentifier)new NTAccount(@"NT SERVICE\TrustedInstaller")
        .Translate(typeof(SecurityIdentifier));

    private ApprovedImage(FileStream file) => this.file = file;

    internal static ApprovedImage Pin(string executable)
    {
        var path = RequireLocalExecutable(executable);
        var root = TrustedRoot(path.FullName);
        var current = new DirectoryInfo(root);
        Check(current);
        foreach (var part in Path.GetRelativePath(root, path.DirectoryName!).Split(Path.DirectorySeparatorChar))
        {
            if (part == ".") continue;
            current = new DirectoryInfo(Path.Combine(current.FullName, part));
            Check(current);
        }
        Check(path);
        return new(File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read));
    }

    private static FileInfo RequireLocalExecutable(string executable)
    {
        var path = new FileInfo(executable);
        if (!executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || executable.AsSpan(2).Contains(':') ||
            !string.Equals(executable, path.FullName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Specify a local Windows executable.");
        return path;
    }

    private static string TrustedRoot(string file)
    {
        string[] roots = [Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
        foreach (var root in roots)
            if (Path.IsPathFullyQualified(root) && file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return root;
        throw new UnauthorizedAccessException("Elevated apps must be installed in System32 or Program Files.");
    }

    private static FileSystemSecurity Security(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Elevated application paths cannot contain links.");
        return entry is FileInfo file ? file.GetAccessControl() : ((DirectoryInfo)entry).GetAccessControl();
    }

    private static void Check(FileSystemInfo entry)
    {
        var acl = Security(entry);
        RequireOwner(new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0));
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (AllowsChanges(rule) && !Trusted((SecurityIdentifier)rule.IdentityReference))
                throw new UnauthorizedAccessException("Elevated applications and their folders cannot be writable by ordinary users.");
        }
    }

    private static void RequireOwner(RawSecurityDescriptor descriptor)
    {
        if (descriptor.DiscretionaryAcl is null || !Trusted(descriptor.Owner))
            throw new UnauthorizedAccessException("Elevated applications must have administrator-owned files and folders.");
    }

    private static bool Trusted(SecurityIdentifier? sid) => sid is not null && (sid == Installer ||
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    private static bool AllowsChanges(FileSystemAccessRule rule) =>
        rule.AccessControlType == AccessControlType.Allow && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
        ((int)rule.FileSystemRights & 0x500D0156) != 0; // Same write, delete and ownership rights as ServiceRegistration.ps1.

    internal async Task<string> DigestAsync(CancellationToken ct) => Convert.ToHexString(await SHA256.HashDataAsync(file, ct));

    public void Dispose() => file.Dispose();
}

internal sealed class ApprovedPrograms : IDisposable
{
    private readonly List<ApprovedImage> images = [];

    internal async Task<string> PinAsync(HostedApp app, CancellationToken ct)
    {
        if (app.WorkingDirectory != Path.GetDirectoryName(app.Executable))
            throw new InvalidDataException("Unexpected elevated app working directory.");
        var image = ApprovedImage.Pin(app.Executable);
        images.Add(image);
        return await image.DigestAsync(ct);
    }

    internal async Task<string> PinAsync(NativeSshServer server, CancellationToken ct)
    {
        async Task<string> DescribeAsync(HostedApp app) =>
            $"{app.Executable}\nSHA-256: {await PinAsync(app, ct)}";
        var shell = await DescribeAsync(server.Shell);
        var interpreter = await DescribeAsync(server.Interpreter);
        var sftp = server.Sftp is null ? "not installed" : await DescribeAsync(server.Sftp);
        return $"Interactive shell: {shell}\nCommand interpreter: {interpreter}\nSFTP: {sftp}";
    }

    public void Dispose()
    {
        foreach (var image in images) image.Dispose();
    }
}

internal sealed class WindowsAppReview(string directory, CredentialProtection credentials, string account,
    Func<string, CancellationToken, Task<bool>> confirm)
{
    internal Task<ApprovedApp> ReviewAsync(AppOffer offer, CancellationToken ct)
    {
        // Never resolve DLLs or relative paths against a writable directory supplied by the caller.
        if (offer.App is null) return OpenAsync(offer, null, ct);
        var app = offer.App with { WorkingDirectory = Path.GetDirectoryName(offer.App.Executable)! };
        return OpenAsync(offer with { App = app }, null, ct);
    }

    internal Task<ApprovedApp> AdoptAsync(AppGrant grant, CancellationToken ct) => OpenAsync(grant.Offer, grant, ct);

    private async Task<ApprovedApp> OpenAsync(AppOffer offer, AppGrant? previous, CancellationToken ct)
    {
        offer.Validate();
        var server = offer.IsSshServer ? new NativeSshServer(ApprovedEnvironment.UserHome, offer.Ssh, elevated: true) : null;
        var images = new ApprovedPrograms();
        try
        {
            var digest = server is null ? await images.PinAsync(offer.App!, ct) : await images.PinAsync(server, ct);
            var grant = await AuthorizeAsync(offer, previous, digest, ct);
            return new(grant, CreateEndpoint(offer, server), images);
        }
        catch { images.Dispose(); throw; }
    }

    private AppEndpoint CreateEndpoint(AppOffer offer, SshPrograms? server)
    {
        var keys = offer.ApprovedKeys();
        var access = new AppAccess(directory, credentials, () => keys);
        return server is null
            ? new AppEndpoint(offer.App!, access, () => ApprovedEnvironment.Create(directory))
            : new AppEndpoint(server, access, ServerEnvironment);
    }

    private IDictionary<string, string> ServerEnvironment()
    {
        var result = ApprovedEnvironment.Create(directory);
        result["NoDefaultCurrentDirectoryInExePath"] = "1";
        return result;
    }

    private async Task<AppGrant> AuthorizeAsync(AppOffer offer, AppGrant? previous, string digest, CancellationToken ct)
    {
        var text = offer.Review(account, digest);
        if (previous is not null)
        {
            if (previous.Digest != digest) throw new InvalidDataException("The approved application changed during handoff.");
            return previous;
        }
        if (!await confirm(text, ct)) throw new OperationCanceledException("Administrator review declined.");
        return new(Guid.NewGuid(), offer, digest);
    }
}
