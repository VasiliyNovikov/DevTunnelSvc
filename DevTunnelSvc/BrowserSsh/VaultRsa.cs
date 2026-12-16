using System.Security.Cryptography;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Crypto.Utilities;
using Buffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace DevTunnelSvc.BrowserSsh;

internal sealed class VaultRsa : PublicKeyAlgorithm
{
    internal static VaultRsa Sha512 { get; } = new(Rsa.RsaWithSha512, HmacAlgorithm.Sha512);
    internal static VaultRsa Sha256 { get; } = new(Rsa.RsaWithSha256, HmacAlgorithm.Sha256);

    private VaultRsa(string name, string hash) : base(name, Rsa.KeyAlgorithmName, hash) { }

    public override IKeyPair CreateKeyPair() => new Key();
    public override IKeyPair GenerateKeyPair(int? keySizeInBits = null) => throw new NotSupportedException();
    public override IVerifier CreateVerifier(IKeyPair keyPair) => new Signature((Key)keyPair, this);
    public override ISigner CreateSigner(IKeyPair keyPair) => new Signature((Key)keyPair, this);

    internal sealed class Key : IKeyPair
    {
        private byte[]? encoded;
        private RsaKeyParameters? parameters;
        internal RsaKeyParameters Parameters => parameters ?? throw new InvalidOperationException();
        internal byte[]? LoginSignature { get; set; }
        public string KeyAlgorithmName => Rsa.KeyAlgorithmName;
        public string? Comment { get; set; }
        public bool HasPrivateKey => LoginSignature is not null;

        public void SetPublicKeyBytes(Buffer keyBytes)
        {
            var bytes = keyBytes.ToArray();
            if (OpenSshPublicKeyUtilities.ParsePublicKey(bytes) is not RsaKeyParameters rsa || rsa.Modulus.BitLength < 2048)
                throw new InvalidDataException("Invalid RSA public key.");
            parameters = rsa;
            encoded = bytes;
        }

        public Buffer GetPublicKeyBytes(string? algorithmName = null) => encoded ?? throw new InvalidOperationException();
        public void Dispose() => LoginSignature = null;
    }

    private sealed class Signature(Key key, VaultRsa algorithm) : ISigner, IVerifier
    {
        public int DigestLength => (key.Parameters.Modulus.BitLength + 7) / 8;

        public bool Verify(Buffer data, Buffer signature)
        {
            var verifier = new RsaDigestSigner(algorithm == Sha512 ? new Sha512Digest() : new Sha256Digest());
            verifier.Init(false, key.Parameters);
            verifier.BlockUpdate(data.Span);
            return verifier.VerifySignature(signature.ToArray());
        }

        public void Sign(Buffer data, Buffer signature)
        {
            // The SDK signs synchronously. Use the relay's one-use signature only for the exact login it signed.
            if (key.LoginSignature is not { } loginSignature || loginSignature.Length != signature.Count || !Verify(data, loginSignature))
                throw new CryptographicException("Invalid SSH login signature.");
            loginSignature.CopyTo(signature.Span);
            key.LoginSignature = null;
        }

        public void Dispose() { }
    }
}
