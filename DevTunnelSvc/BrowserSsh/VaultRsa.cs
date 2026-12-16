using System.Security.Cryptography;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Crypto.Utilities;
using Buffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace DevTunnelSvc.BrowserSsh;

internal sealed class VaultRsa() : PublicKeyAlgorithm(Rsa.RsaWithSha512, Rsa.KeyAlgorithmName, HmacAlgorithm.Sha512)
{
    public override IKeyPair CreateKeyPair() => new Key();
    public override IKeyPair GenerateKeyPair(int? keySizeInBits = null) => throw new NotSupportedException();
    public override IVerifier CreateVerifier(IKeyPair keyPair) => (Key)keyPair;
    public override ISigner CreateSigner(IKeyPair keyPair) => (Key)keyPair;

    internal sealed class Key(byte[]? loginSignature = null) : IKeyPair, ISigner, IVerifier
    {
        private byte[]? encoded;
        private RsaKeyParameters? key;
        public string KeyAlgorithmName => Rsa.KeyAlgorithmName;
        public string? Comment { get; set; }
        public bool HasPrivateKey => loginSignature is not null;
        public int DigestLength => key is null ? throw new InvalidOperationException() : (key.Modulus.BitLength + 7) / 8;

        public void SetPublicKeyBytes(Buffer keyBytes)
        {
            var bytes = keyBytes.ToArray();
            if (OpenSshPublicKeyUtilities.ParsePublicKey(bytes) is not RsaKeyParameters rsa || rsa.Modulus.BitLength < 2048)
                throw new InvalidDataException("Invalid RSA public key.");
            key = rsa;
            encoded = bytes;
        }

        public Buffer GetPublicKeyBytes(string? algorithmName = null) => encoded ?? throw new InvalidOperationException();

        public bool Verify(Buffer data, Buffer signature)
        {
            var verifier = new RsaDigestSigner(new Sha512Digest());
            verifier.Init(false, key);
            verifier.BlockUpdate(data.Span);
            return verifier.VerifySignature(signature.ToArray());
        }

        public void Sign(Buffer data, Buffer signature)
        {
            // The SDK signs synchronously. Use the relay's one-use signature only for the exact login it signed.
            if (loginSignature is null || loginSignature.Length != signature.Count || !Verify(data, loginSignature))
                throw new CryptographicException("Invalid SSH login signature.");
            loginSignature.CopyTo(signature.Span);
            loginSignature = null;
        }

        public void Dispose() { }
    }
}
