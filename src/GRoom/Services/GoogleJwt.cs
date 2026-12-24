using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GRoom.Services;

/// <summary>Signs the RS256 assertion for Google's OAuth JWT bearer flow; avoids an SDK dependency.</summary>
public static class GoogleJwt
{
    public static string Create(string clientEmail, string tokenUri, string scope, string? impersonate, string privateKeyPem, DateTimeOffset now)
    {
        var iat = now.ToUnixTimeSeconds();
        var claims = new Dictionary<string, object> { ["iss"] = clientEmail, ["scope"] = scope, ["aud"] = tokenUri, ["iat"] = iat, ["exp"] = iat + 3600 };
        if (!string.IsNullOrWhiteSpace(impersonate)) claims["sub"] = impersonate;

        var unsigned = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" })) + "." + B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        return unsigned + "." + B64(rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
