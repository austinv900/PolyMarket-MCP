using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Auth;

/// <summary>
/// Issues self-contained tokens encrypted with AES-256-GCM. Nothing is stored on the server, so accounts share no state
/// and any replica holding the same key can serve any caller.
/// </summary>
public sealed class TokenSealer(ServerOptions options, TimeProvider time)
{
    private const int NonceSize = 12, TagSize = 16;
    private readonly byte[] _key = options.TokenEncryptionKey ?? RandomNumberGenerator.GetBytes(32);

    public sealed record AccessToken(string KeyId, byte[] Seed, string[] Scopes, long Exp);
    public sealed record RefreshToken(string KeyId, string[] Scopes, long Exp);
    public sealed record AuthorizationCode(string KeyId, string[] Scopes, string RedirectUri, string Challenge, string Id, long Exp);

    public string SealAccess(PolymarketCredentials c, string[] scopes) =>
        Seal(new AccessToken(c.KeyId, c.Seed, scopes, Expiry(options.AccessTokenLifetime)));

    /// <summary>Carries no secret: redeeming it still requires the client to send its Secret Key.</summary>
    public string SealRefresh(string keyId, string[] scopes) =>
        Seal(new RefreshToken(keyId, scopes, Expiry(options.RefreshTokenLifetime)));

    public string SealCode(string keyId, string[] scopes, string redirectUri, string challenge) =>
        Seal(new AuthorizationCode(keyId, scopes, redirectUri, challenge, Guid.NewGuid().ToString("N"), Expiry(TimeSpan.FromMinutes(1))));

    public AccessToken? OpenAccess(string? token) => Open<AccessToken>(token) is { } t && Live(t.Exp) ? t : null;
    public RefreshToken? OpenRefresh(string? token) => Open<RefreshToken>(token) is { } t && Live(t.Exp) ? t : null;
    public AuthorizationCode? OpenCode(string? token) => Open<AuthorizationCode>(token) is { } t && Live(t.Exp) ? t : null;

    private long Expiry(TimeSpan lifetime) => time.GetUtcNow().Add(lifetime).ToUnixTimeSeconds();
    private bool Live(long exp) => time.GetUtcNow().ToUnixTimeSeconds() < exp;

    // The token kind is authenticated data, so one kind can never be opened as another.
    private string Seal<T>(T payload)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        var output = new byte[NonceSize + plain.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceSize, plain.Length), output.AsSpan(NonceSize + plain.Length), Kind<T>());
        CryptographicOperations.ZeroMemory(plain);
        return Base64Url.EncodeToString(output);
    }

    private T? Open<T>(string? token) where T : class
    {
        if (string.IsNullOrEmpty(token) || token.Length > 4096) return null;
        try
        {
            var data = Base64Url.DecodeFromChars(token);
            if (data.Length <= NonceSize + TagSize) return null;
            var plain = new byte[data.Length - NonceSize - TagSize];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize, plain.Length), data.AsSpan(NonceSize + plain.Length), plain, Kind<T>());
            var value = JsonSerializer.Deserialize<T>(plain);
            CryptographicOperations.ZeroMemory(plain);
            return value;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException) { return null; }
    }

    private static byte[] Kind<T>() => Encoding.UTF8.GetBytes("polymarket-mcp/" + typeof(T).Name);
}
