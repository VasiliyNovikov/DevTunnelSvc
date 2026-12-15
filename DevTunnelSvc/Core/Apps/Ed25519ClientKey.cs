using System.Text;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.IO;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Buffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace DevTunnelSvc.Apps;

// Extend the SDK's public-key authentication only. The server has its own ECDSA host key.
internal sealed class Ed25519ClientKey() : PublicKeyAlgorithm(Algorithm, Algorithm, "SHA512")
{
    internal const string Algorithm = "ssh-ed25519";

    public override IKeyPair CreateKeyPair() => new ClientKey();
    public override IVerifier CreateVerifier(IKeyPair keyPair) => (ClientKey)keyPair;
    public override IKeyPair GenerateKeyPair(int? keySizeInBits = null) => throw new NotSupportedException();
    public override ISigner CreateSigner(IKeyPair keyPair) => throw new NotSupportedException();

    private sealed class ClientKey : IKeyPair, IVerifier
    {
        private Buffer blob;
        private Buffer key;
        public string KeyAlgorithmName => Algorithm;
        public string? Comment { get; set; }
        public bool HasPrivateKey => false;
        public int DigestLength => Ed25519.SignatureSize;

        public void SetPublicKeyBytes(Buffer keyBytes)
        {
            blob = keyBytes.Copy();
            var reader = new SshDataReader(blob);
            var name = reader.ReadString(Encoding.ASCII);
            key = reader.ReadBinary();
            if (name != Algorithm || key.Count != Ed25519.PublicKeySize || reader.Available != 0 || !Ed25519.ValidatePublicKeyFull(key.Span))
                throw new InvalidDataException("Invalid Ed25519 public key.");
        }

        public Buffer GetPublicKeyBytes(string? algorithmName = null) => blob;

        public bool Verify(Buffer data, Buffer signature) =>
            signature.Count == DigestLength && Ed25519.Verify(signature.Span, key.Span, data.Span);

        public void Dispose() { }
    }
}
