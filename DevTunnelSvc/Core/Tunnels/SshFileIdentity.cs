using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Tmds.Ssh;

namespace DevTunnelSvc.Tunnels;

internal sealed class SshFileIdentity : PrivateKeyCredential
{
    private SshFileIdentity(string path, Func<CancellationToken, ValueTask<Key>> takeKey) : base(takeKey, path) { }

    internal static async Task<T> WithKeyAsync<T>(string path, Func<PrivateKeyCredential, Task<T>> connect, CancellationToken ct)
    {
        // Parse before connecting: the SSH library otherwise reports all file/format errors as "publickey skipped".
        var key = await ReadAsync(path, ct);
        ValueTask<Key> Take(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var owned = key;
            key = default; // The SSH library disposes the signing key once it takes it.
            return ValueTask.FromResult(owned);
        }
        try { return await connect(new SshFileIdentity(path, Take)); }
        finally { key.Dispose(); } // Also release it if the handshake never reaches user authentication.
    }

    private static async Task<Key> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var reader = File.OpenText(path);
        var length = reader.BaseStream.Length;
        if (length is <= 0 or > 128 * 1024) throw new InvalidDataException($"SSH private key '{path}' is empty or too large.");
        var chars = new char[(int)length];
        try
        {
            var count = await reader.ReadBlockAsync(chars.AsMemory(), ct);
            return Decode(chars.AsMemory(0, count), path);
        }
        finally { CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chars.AsSpan())); }
    }

    private static Key Decode(ReadOnlyMemory<char> pem, string path)
    {
        try
        {
            var fields = PemEncoding.Find(pem.Span);
            var block = pem[fields.Location];
            return pem.Span[fields.Label] switch
            {
                "OPENSSH PRIVATE KEY" => new Key(block),
                "RSA PRIVATE KEY" or "PRIVATE KEY" => ImportRsa(block.Span),
                _ => throw new NotSupportedException(),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or FormatException or InvalidDataException or
            IOException or NotSupportedException or SshException)
        {
            // Do not surface parser messages containing data from the identity file.
            throw new InvalidDataException($"Cannot load SSH private key '{path}'. Select an unencrypted OpenSSH private key or RSA PEM private key, not a .pub file.");
        }
    }

    private static Key ImportRsa(ReadOnlySpan<char> pem)
    {
        var rsa = RSA.Create();
        try { rsa.ImportFromPem(pem); return new Key(rsa); }
        catch { rsa.Dispose(); throw; }
    }
}
