using System.Security.Cryptography;
using System.Text;
using DevTunnelSvc.Apps;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.EC;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Buffer = Microsoft.DevTunnels.Ssh.Buffer;
using SshEcdsa = Microsoft.DevTunnels.Ssh.Algorithms.ECDsa;

namespace DevTunnelSvc.BrowserSsh;

internal static class BrowserAlgorithms
{
    private static readonly ECDomainParameters Curve = new(CustomNamedCurves.GetByName("secp256r1"));

    internal static SshSessionConfiguration Create()
    {
        var config = new SshSessionConfiguration();
        UseOnly(config.AuthenticationMethods, AuthenticationMethods.PublicKey);
        UseOnly(config.KeyExchangeAlgorithms, new P256Exchange());
        UseOnly(config.EncryptionAlgorithms, new AesCtr());
        SetPublicKeys(config, VaultRsa.Sha512, VaultRsa.Sha256);
        return config;
    }

    // Append the hosted-app key type so pinned OpenSSH servers keep their existing host-key preference.
    private static void SetPublicKeys(SshSessionConfiguration config, VaultRsa preferred, VaultRsa alternate) =>
        UseOnly(config.PublicKeyAlgorithms, new Ed25519ClientKey(), preferred, alternate, new P256HostKey());

    internal static VaultRsa? SelectLoginAlgorithm(SshClientSession session)
    {
        if (session.ProtocolExtensions?.GetValueOrDefault(SshProtocolExtensionNames.ServerSignatureAlgorithms) is not { } names)
            return VaultRsa.Sha512;
        var supported = names.Split(',');
        if (supported.Contains(Rsa.RsaWithSha512, StringComparer.Ordinal)) return VaultRsa.Sha512;
        if (!supported.Contains(Rsa.RsaWithSha256, StringComparer.Ordinal)) return null;

        // The SDK signs with the first algorithm matching the key format (ssh-rsa).
        // Reorder this session only, keeping both host algorithms available for rekey.
        SetPublicKeys(session.Config, VaultRsa.Sha256, VaultRsa.Sha512);
        return VaultRsa.Sha256;
    }

    private static void UseOnly<T>(ICollection<T> defaults, params T[] supported)
    {
        defaults.Clear();
        foreach (var item in supported) defaults.Add(item);
    }

    // The SDK's built-in EC and AES implementations need native cryptography unavailable in browsers.
    private static ECPublicKeyParameters PublicPoint(Buffer encoded) =>
        new(Curve.Curve.DecodePoint(encoded.Span), Curve);

    private sealed class P256Exchange() : KeyExchangeAlgorithm("ecdh-sha2-nistp256", 256, HmacAlgorithm.Sha256, 32)
    {
        public override IKeyExchange CreateKeyExchange() => new Exchange();

        private sealed class Exchange : IKeyExchange
        {
            private readonly ECDHBasicAgreement agreement = new();
            public int DigestLength => SHA256.HashSizeInBytes;

            public Buffer StartKeyExchange()
            {
                var generator = new ECKeyPairGenerator();
                generator.Init(new ECKeyGenerationParameters(Curve, new SecureRandom()));
                var pair = generator.GenerateKeyPair();
                agreement.Init(pair.Private);
                return ((ECPublicKeyParameters)pair.Public).Q.GetEncoded(false);
            }

            public Buffer DecryptKeyExchange(Buffer exchangeValue)
            {
                var secret = agreement.CalculateAgreement(PublicPoint(exchangeValue));
                return BigInt.FromByteArray(secret.ToByteArrayUnsigned(), unsigned: true).ToBuffer();
            }

            public void Sign(Buffer data, Buffer signature) => SHA256.HashData(data.Span, signature.Span);
            public void Dispose() { }
        }
    }

    private sealed class P256HostKey() : PublicKeyAlgorithm(SshEcdsa.ECDsaSha2Nistp256, SshEcdsa.ECDsaSha2Nistp256, HmacAlgorithm.Sha256)
    {
        public override IKeyPair CreateKeyPair() => new HostKey();
        public override IVerifier CreateVerifier(IKeyPair keyPair) => (HostKey)keyPair;
        public override ISigner CreateSigner(IKeyPair keyPair) => throw new NotSupportedException("Host verification only.");
        public override IKeyPair GenerateKeyPair(int? keySizeInBits = null) => throw new NotSupportedException("Host verification only.");

        private sealed class HostKey : IKeyPair, IVerifier
        {
            private readonly ECDsaSigner verifier = new();
            private Buffer encoded;
            public string KeyAlgorithmName => SshEcdsa.ECDsaSha2Nistp256;
            public string? Comment { get; set; }
            public bool HasPrivateKey => false;
            // The SSH signature contains two length-prefixed integers with optional sign padding.
            public int DigestLength => 2 * (sizeof(uint) + 32 + 1);

            public void SetPublicKeyBytes(Buffer keyBytes)
            {
                var reader = new SshDataReader(keyBytes);
                if (reader.ReadString(Encoding.ASCII) != KeyAlgorithmName || reader.ReadString(Encoding.ASCII) != "nistp256")
                    throw new InvalidDataException("Expected an ECDSA P-256 host key.");
                var point = reader.ReadBinary();
                if (reader.Available != 0) throw new InvalidDataException("Unexpected data after SSH host key.");
                verifier.Init(false, PublicPoint(point));
                encoded = keyBytes.Copy();
            }

            public Buffer GetPublicKeyBytes(string? algorithmName = null) => encoded;

            public bool Verify(Buffer data, Buffer signature)
            {
                if (signature.Count > DigestLength) return false;
                var reader = new SshDataReader(signature);
                var r = new BigInteger(reader.ReadBigInt().ToByteArray());
                var s = new BigInteger(reader.ReadBigInt().ToByteArray());
                return reader.Available == 0 && verifier.VerifySignature(SHA256.HashData(data.Span), r, s);
            }

            public void Dispose() { }
        }
    }

    private sealed class AesCtr() : EncryptionAlgorithm("aes256-ctr", "AES", CipherModeEx.CTR, 256)
    {
        public override ICipher CreateCipher(bool isEncryption, Buffer key, Buffer iv) => new Cipher(key, iv);

        private sealed class Cipher : ICipher
        {
            private readonly SicBlockCipher cipher = new(new AesEngine());
            public int BlockLength => cipher.GetBlockSize();

            internal Cipher(Buffer key, Buffer iv) =>
                cipher.Init(true, new ParametersWithIV(new KeyParameter(key.Span), iv.Span));

            public void Transform(Buffer input, Buffer output)
            {
                for (var offset = 0; offset < input.Count; offset += BlockLength)
                    cipher.ProcessBlock(input.Span[offset..], output.Span[offset..]);
            }

            public void Dispose() => cipher.Reset();
        }
    }
}
