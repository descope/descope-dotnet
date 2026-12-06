using System.Text;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Descope.Test.Helpers;

/// <summary>Generates an ML-DSA-44 key pair and signs JWTs with it (RFC 9964 JOSE, alg "ML-DSA-44").</summary>
public sealed class MLDsaTestSigner
{
    private readonly MLDsaPrivateKeyParameters _privateKey;
    private readonly MLDsaPublicKeyParameters _publicKey;

    public MLDsaTestSigner(string kid)
    {
        Kid = kid;
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_44));
        var pair = generator.GenerateKeyPair();
        _privateKey = (MLDsaPrivateKeyParameters)pair.Private;
        _publicKey = (MLDsaPublicKeyParameters)pair.Public;
    }

    public string Kid { get; }

    public object Jwk() => new { alg = "ML-DSA-44", kid = Kid, kty = "AKP", pub = Base64UrlEncoder.Encode(_publicKey.GetEncoded()), use = "sig" };

    public string Sign(string? kid = null)
    {
        var header = Base64UrlEncoder.Encode($"{{\"alg\":\"ML-DSA-44\",\"kid\":\"{kid ?? Kid}\",\"typ\":\"JWT\"}}");
        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var payload = Base64UrlEncoder.Encode($"{{\"sub\":\"user\",\"exp\":{exp}}}");
        var signingInput = Encoding.ASCII.GetBytes($"{header}.{payload}");

        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_44, deterministic: false);
        signer.Init(true, _privateKey);
        signer.BlockUpdate(signingInput, 0, signingInput.Length);
        return $"{header}.{payload}.{Base64UrlEncoder.Encode(signer.GenerateSignature())}";
    }
}
