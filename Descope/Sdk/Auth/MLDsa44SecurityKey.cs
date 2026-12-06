using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Descope;

/// <summary>
/// An ML-DSA-44 (FIPS 204) public key that verifies JOSE signatures (RFC 9964, alg "ML-DSA-44").
/// Verification uses BouncyCastle, so it works on every target framework and platform.
/// </summary>
internal sealed class MLDsa44SecurityKey : SecurityKey
{
    internal const string Algorithm = "ML-DSA-44";

    private static readonly CryptoProviderFactory VerifierFactory = new()
    {
        CustomCryptoProvider = new MLDsa44CryptoProvider(),
        CacheSignatureProviders = false,
    };

    private readonly int _keySize;

    public MLDsa44SecurityKey(byte[] publicKey)
    {
        PublicKey = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_44, publicKey);
        _keySize = publicKey.Length * 8;
        CryptoProviderFactory = VerifierFactory;
    }

    internal MLDsaPublicKeyParameters PublicKey { get; }

    public override int KeySize => _keySize;

    private sealed class MLDsa44CryptoProvider : ICryptoProvider
    {
        public bool IsSupportedAlgorithm(string algorithm, params object[] args) => algorithm == Algorithm;

        public object Create(string algorithm, params object[] args) => new Verifier((MLDsa44SecurityKey)args[0]);

        public void Release(object cryptoInstance) => (cryptoInstance as IDisposable)?.Dispose();
    }

    private sealed class Verifier : SignatureProvider
    {
        private readonly MLDsaPublicKeyParameters _publicKey;

        public Verifier(MLDsa44SecurityKey key) : base(key, MLDsa44SecurityKey.Algorithm) => _publicKey = key.PublicKey;

        public override byte[] Sign(byte[] input) => throw new NotSupportedException("ML-DSA-44 keys are only used to verify signatures");

        public override bool Verify(byte[] input, byte[] signature) =>
            Verify(input, 0, input.Length, signature, 0, signature.Length);

        public override bool Verify(byte[] input, int inputOffset, int inputLength, byte[] signature, int signatureOffset, int signatureLength)
        {
            var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_44, deterministic: false);
            signer.Init(false, _publicKey);
            signer.BlockUpdate(input, inputOffset, inputLength);
            if (signatureOffset != 0 || signatureLength != signature.Length)
            {
                var copy = new byte[signatureLength];
                Buffer.BlockCopy(signature, signatureOffset, copy, 0, signatureLength);
                signature = copy;
            }
            return signer.VerifySignature(signature);
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
