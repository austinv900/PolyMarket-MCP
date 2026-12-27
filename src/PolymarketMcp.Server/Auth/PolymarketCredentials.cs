using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace PolymarketMcp.Server.Auth;

/// <summary>One Polymarket US API key. A class, not a record, so it never prints its secret.</summary>
public sealed class PolymarketCredentials
{
    private readonly Ed25519PrivateKeyParameters _key;

    private PolymarketCredentials(string keyId, byte[] seed)
    {
        KeyId = keyId;
        Seed = seed;
        _key = new Ed25519PrivateKeyParameters(seed, 0);
    }

    public string KeyId { get; }
    internal byte[] Seed { get; }

    /// <summary>Shows enough of the key ID to tell accounts apart.</summary>
    public string MaskedKeyId => KeyId.Length <= 8 ? "****" : KeyId[..4] + "…" + KeyId[^4..];

    /// <summary>Parses a Key ID and base64 Secret Key (32-byte seed, or 64 bytes of seed + public key).</summary>
    /// <exception cref="FormatException">Either value is malformed. The message never contains the secret.</exception>
    public static PolymarketCredentials Parse(string? keyId, string? secretKey)
    {
        keyId = keyId?.Trim();
        if (string.IsNullOrEmpty(keyId) || keyId.Length > 128 || !keyId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
            throw new FormatException("The Key ID is missing or malformed.");

        // An unescaped '+' in a form post arrives as a space, so a leading or trailing space may be part of the key.
        // Try it that way first, then as ordinary padding from a paste.
        var text = (secretKey ?? "").Trim('\r', '\n', '\t');
        return new PolymarketCredentials(keyId, Decode(text.Replace(' ', '+')) ?? Decode(text.Trim().Replace(' ', '+'))
            ?? throw new FormatException("The Secret Key is not a base64 Ed25519 key."));
    }

    private static byte[]? Decode(string text)
    {
        var bytes = new byte[text.Length];
        return Convert.TryFromBase64String(text, bytes, out var length) && length is (32 or 64) ? bytes[..32] : null;
    }

    internal static PolymarketCredentials FromSeed(string keyId, byte[] seed) => new(keyId, seed);

    /// <summary>Signs timestamp + METHOD + path. The query string is not part of the signature.</summary>
    public string Sign(long timestampMs, string method, string path)
    {
        var message = Encoding.UTF8.GetBytes($"{timestampMs}{method}{path}");
        var signer = new Ed25519Signer();
        signer.Init(true, _key);
        signer.BlockUpdate(message, 0, message.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    public override string ToString() => $"Polymarket key {MaskedKeyId}";
}
