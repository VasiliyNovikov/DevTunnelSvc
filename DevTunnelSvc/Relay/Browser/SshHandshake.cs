using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DevTunnelSvc.Protocol;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace DevTunnelSvc.Relay;

// Only inspect the clear-text initial exchange. The host signature on the first
// exchange hash authenticates the SSH session ID without exposing session keys.
internal sealed class SshHandshake
{
    private byte[]? buffer = new byte[64 * 1024];
    private int size, offset;
    private bool identified, negotiated;
    private volatile HostProof? proof;

    internal void Observe(ReadOnlySpan<byte> bytes)
    {
        if (buffer is null) return;
        if (bytes.Length > buffer.Length - size) throw InvalidExchange();
        bytes.CopyTo(buffer.AsSpan(size));
        size += bytes.Length;
        while (buffer is not null && size > offset)
        {
            var remaining = buffer.AsSpan(offset, size - offset);
            var consumed = identified ? Packet(remaining) : Identification(remaining);
            if (consumed == 0) break;
            offset += consumed;
        }
    }

    private int Identification(ReadOnlySpan<byte> remaining)
    {
        int newline = remaining.IndexOf((byte)'\n');
        if (newline < 0) return 0;
        identified = remaining.StartsWith("SSH-2.0-"u8);
        return newline + 1;
    }

    private int Packet(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 6) return 0;
        var length = BinaryPrimitives.ReadInt32BigEndian(bytes);
        var padding = bytes[4];
        if (length is < 6 or > 35000 || padding < 4 || padding > length - 2) throw InvalidExchange();
        if (bytes.Length < length + 4) return 0;
        var payload = bytes.Slice(5, length - padding - 1);
        switch (payload[0])
        {
            case 2 or 4: break; // SSH_MSG_IGNORE / DEBUG
            case 20 when !negotiated: negotiated = true; break;
            case 31 when negotiated:
                proof = HostProof.Parse(payload[1..]);
                buffer = null;
                break;
            default: throw InvalidExchange();
        }
        return length + 4;
    }

    internal byte[] Authorize(SshLogin request, string username, byte[] publicKey)
    {
        if (request.Algorithm is not ("rsa-sha2-256" or "rsa-sha2-512") || request.Session.Length is not (32 or 48 or 64))
            throw InvalidExchange();
        var observed = proof ?? throw InvalidExchange();
        proof = null;
        observed.Verify(request.Host, request.Session);
        // RFC 4252 section 7: never accept a caller-supplied message or digest.
        using var login = new MemoryStream();
        WriteString(login, request.Session);
        login.WriteByte(50);
        WriteString(login, Encoding.UTF8.GetBytes(username));
        WriteString(login, "ssh-connection"u8);
        WriteString(login, "publickey"u8);
        login.WriteByte(1);
        WriteString(login, Encoding.ASCII.GetBytes(request.Algorithm));
        WriteString(login, publicKey);
        return login.ToArray();
    }

    private static void WriteString(Stream stream, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        stream.Write(length);
        stream.Write(value);
    }

    internal static RelayError InvalidExchange() => new(403, "The SSH host or session could not be verified.");
}

internal sealed class HostProof(byte[] key, byte[] signature)
{
    internal static HostProof Parse(ReadOnlySpan<byte> payload)
    {
        var fields = new SshFields(payload);
        var host = fields.Read();
        fields.Read(); // Server's ephemeral public value.
        var signed = fields.Read();
        fields.Finish();
        return new(host, signed);
    }

    internal void Verify(string fingerprint, byte[] session)
    {
        var actual = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
        if (actual != fingerprint) throw SshHandshake.InvalidExchange();
        var fields = new SshFields(signature);
        var algorithm = Encoding.ASCII.GetString(fields.Read());
        var value = fields.Read();
        fields.Finish();
        try
        {
            var host = OpenSshPublicKeyUtilities.ParsePublicKey(key);
            var verifier = Verifier(algorithm, host);
            verifier.Init(false, host);
            verifier.BlockUpdate(session, 0, session.Length);
            if (!verifier.VerifySignature(host is ECPublicKeyParameters ? EcdsaSignature(value) : value))
                throw SshHandshake.InvalidExchange();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or CryptoException or IOException)
        {
            throw SshHandshake.InvalidExchange();
        }
    }

    private static ISigner Verifier(string algorithm, AsymmetricKeyParameter key) => SignerUtilities.GetSigner((algorithm, key) switch
    {
        ("ssh-ed25519", Ed25519PublicKeyParameters) => "Ed25519",
        ("rsa-sha2-256", RsaKeyParameters) => "SHA256withRSA",
        ("rsa-sha2-512", RsaKeyParameters) => "SHA512withRSA",
        ("ecdsa-sha2-nistp256", ECPublicKeyParameters) => "SHA256withECDSA",
        ("ecdsa-sha2-nistp384", ECPublicKeyParameters) => "SHA384withECDSA",
        ("ecdsa-sha2-nistp521", ECPublicKeyParameters) => "SHA512withECDSA",
        _ => throw SshHandshake.InvalidExchange()
    });

    private static byte[] EcdsaSignature(byte[] signature)
    {
        var fields = new SshFields(signature);
        var value = new DerSequence(new DerInteger(new BigInteger(1, fields.Read())), new DerInteger(new BigInteger(1, fields.Read())));
        fields.Finish();
        return value.GetDerEncoded();
    }

    private ref struct SshFields(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        internal byte[] Read()
        {
            if (remaining.Length < 4) throw SshHandshake.InvalidExchange();
            var length = BinaryPrimitives.ReadInt32BigEndian(remaining);
            if (length is < 1 or > 4096 || length > remaining.Length - 4) throw SshHandshake.InvalidExchange();
            var field = remaining.Slice(4, length);
            remaining = remaining[(4 + length)..];
            return field.ToArray();
        }

        internal readonly void Finish()
        {
            if (!remaining.IsEmpty) throw SshHandshake.InvalidExchange();
        }
    }
}
