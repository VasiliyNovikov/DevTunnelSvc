using System.Security.Cryptography;
using DevTunnelSvc.Apps;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Messages;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.EC;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Buffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace DevTunnelSvc.BrowserSsh;

internal static class BrowserAlgorithms
{
    internal static SshSessionConfiguration Create()
    {
        var config = new SshSessionConfiguration();
        UseOnly(config.AuthenticationMethods, AuthenticationMethods.PublicKey);
        UseOnly(config.KeyExchangeAlgorithms, new P256());
        UseOnly(config.EncryptionAlgorithms, new AesCtr());
        UseOnly(config.PublicKeyAlgorithms, new Ed25519ClientKey(), VaultRsa.Sha512, VaultRsa.Sha256);
        return config;
    }

    internal static VaultRsa? SelectLoginAlgorithm(SshClientSession session)
    {
        if (session.ProtocolExtensions?.GetValueOrDefault(SshProtocolExtensionNames.ServerSignatureAlgorithms) is not { } names)
            return VaultRsa.Sha512;
        var supported = names.Split(',');
        if (supported.Contains(Rsa.RsaWithSha512, StringComparer.Ordinal)) return VaultRsa.Sha512;
        if (!supported.Contains(Rsa.RsaWithSha256, StringComparer.Ordinal)) return null;

        // The SDK signs with the first algorithm matching the key format (ssh-rsa).
        // Reorder this session only, keeping both host algorithms available for rekey.
        var algorithms = session.Config.PublicKeyAlgorithms;
        algorithms.Remove(VaultRsa.Sha512);
        algorithms.Add(VaultRsa.Sha512);
        return VaultRsa.Sha256;
    }

    private static void UseOnly<T>(ICollection<T> defaults, params T[] supported)
    {
        defaults.Clear();
        foreach (var item in supported) defaults.Add(item);
    }

    // The SDK's built-in ECDH and AES implementations need native cryptography unavailable in browsers.
    private sealed class P256() : KeyExchangeAlgorithm("ecdh-sha2-nistp256", 256, HmacAlgorithm.Sha256, 32)
    {
        public override IKeyExchange CreateKeyExchange() => new Exchange();

        private sealed class Exchange : IKeyExchange
        {
            private static readonly ECDomainParameters Curve = new(CustomNamedCurves.GetByName("secp256r1"));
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
                var point = Curve.Curve.DecodePoint(exchangeValue.Span);
                var secret = agreement.CalculateAgreement(new ECPublicKeyParameters(point, Curve));
                return BigInt.FromByteArray(secret.ToByteArrayUnsigned(), unsigned: true).ToBuffer();
            }

            public void Sign(Buffer data, Buffer signature) => SHA256.HashData(data.Span, signature.Span);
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
