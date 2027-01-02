using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Kitchen.Api;

/// <summary>Makes what only its holder should know. Only the hash is ever kept.</summary>
public static class Secrets
{
    public static (string Token, byte[] Hash) NewToken()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return (token, Hash(token));
    }

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
