using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Kitchen.Api;

/// <summary>Makes what only its holder should know. Only a token's hash is ever kept, and nothing of a password.</summary>
public static class Secrets
{
    private const string Plain = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    public static (string Token, byte[] Hash) NewToken()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return (token, Hash(token));
    }

    /// <summary>A password to read out or copy, without the letters and digits that look alike.</summary>
    public static string NewPassword() =>
        string.Join('-', Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetString(Plain, 5)));

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
