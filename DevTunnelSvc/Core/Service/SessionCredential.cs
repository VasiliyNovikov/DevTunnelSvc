using DevTunnelSvc.Auth;

namespace DevTunnelSvc.Service;

internal sealed class SessionCredential(CredentialFile file, Func<string, CancellationToken, Task<GitHubCredential>> renew,
    TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim changes = new(1, 1);
    private GitHubCredential? pendingRotation;

    internal bool IsSignedIn => SignInId.HasValue;
    internal Guid? SignInId
    {
        get
        {
            var value = Volatile.Read(ref pendingRotation) ?? file.Read();
            var now = clock.GetUtcNow();
            return value is not null && (value.AccessValidAt(now) || value.CanRefreshAt(now)) ? value.SignInId : null;
        }
    }

    internal async Task ReplaceAsync(GitHubCredential? value, CancellationToken ct)
    {
        await changes.WaitAsync(ct);
        try
        {
            if (value is null)
            {
                Volatile.Write(ref pendingRotation, null);
                file.Delete();
                return;
            }
            // Only the service can assign a new sign-in identity, never the caller supplying the grant.
            file.Write(value with { SignInId = Guid.NewGuid() });
            Volatile.Write(ref pendingRotation, null);
        }
        finally { changes.Release(); }
    }

    internal async Task<string> RequireTokenAsync(CancellationToken ct)
    {
        await changes.WaitAsync(ct);
        try
        {
            var value = pendingRotation is { } pending ? CommitRotation(pending) : file.Read();
            if (value is null) throw new InvalidOperationException("Not signed in. Run 'login --server NAME' first.");
            var now = clock.GetUtcNow();
            if (value.AccessValidAt(now.AddMinutes(1))) return value.AccessToken;
            if (value.CanRefreshAt(now))
                return await RenewAsync(value, ct);
            if (value.AccessValidAt(now)) return value.AccessToken;
            throw new SignInExpiredException();
        }
        finally { changes.Release(); }
    }

    private async Task<string> RenewAsync(GitHubCredential current, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Once sent, GitHub may consume the old refresh token. Let the bounded HTTP exchange and save
        // finish even if the requesting tab closes, then honor cancellation before using the new pair.
        GitHubCredential rotated;
        try { rotated = await renew(current.RefreshToken!, CancellationToken.None); }
        catch (SignInExpiredException) { file.Delete(); throw; }
        rotated = rotated with { SignInId = current.SignInId };
        // Retry a failed disk write, not the old grant.
        Volatile.Write(ref pendingRotation, rotated);
        var saved = CommitRotation(rotated);
        ct.ThrowIfCancellationRequested();
        return saved.AccessToken;
    }

    private GitHubCredential CommitRotation(GitHubCredential value)
    {
        file.Write(value);
        Volatile.Write(ref pendingRotation, null);
        return value;
    }

    public void Dispose()
    {
        Volatile.Write(ref pendingRotation, null);
        changes.Dispose();
    }
}
