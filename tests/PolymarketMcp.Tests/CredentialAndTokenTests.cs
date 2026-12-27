using PolymarketMcp.Server.Auth;

namespace PolymarketMcp.Tests;

public class CredentialAndTokenTests
{
    private const string SeedB64 = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    [Fact]
    public void Signature_matches_an_independent_implementation() => // produced with PyNaCl, which the official SDK uses
        Assert.Equal("wNoDooooXuI+e/ub/zSd+J4+uTOQBFVOUvST1lNBxe7u2gxqYsJX823q6ZHtn4+epfzI/34EyN3PhhLibuGFBw==",
            PolymarketCredentials.Parse("k", SeedB64).Sign(1700000000000, "GET", "/v1/portfolio/positions"));

    [Fact]
    public void Accepts_64_byte_keys_and_spaces_left_by_unescaped_plus_signs()
    {
        var seed = Enumerable.Repeat((byte)0xFB, 32).ToArray();
        var full = Convert.ToBase64String([.. seed, .. new byte[32]]);
        Assert.Contains('+', full);
        Assert.Equal(seed, PolymarketCredentials.Parse("k", full.Replace('+', ' ')).Seed);
        Assert.Equal(seed, PolymarketCredentials.Parse("k", $"  {full}\n").Seed);
    }

    [Theory]
    [InlineData("", SeedB64)]
    [InlineData("bad\r\nid", SeedB64)]
    [InlineData("k", "not base64!")]
    [InlineData("k", "c2hvcnQ=")]
    [InlineData("k", null)]
    public void Rejects_malformed_keys_without_echoing_the_secret(string id, string? secret)
    {
        var ex = Assert.Throws<FormatException>(() => PolymarketCredentials.Parse(id, secret));
        if (!string.IsNullOrEmpty(secret)) Assert.DoesNotContain(secret, ex.Message);
    }

    [Fact]
    public void Printing_an_account_never_shows_the_secret()
    {
        var account = new SignedInAccount(PolymarketCredentials.Parse("12345678-abcd", SeedB64), Scopes.All);
        Assert.DoesNotContain(SeedB64, $"{account} {account.Credentials}");
        Assert.DoesNotContain("12345678-abcd", $"{account}");
    }

    [Fact]
    public void Tokens_expire_and_cannot_be_forged_swapped_or_read_with_another_key()
    {
        var clock = new Clock();
        var options = Kit.Options(("ACCESS_TOKEN_MINUTES", "10"));
        var sealer = new TokenSealer(options, clock);
        var access = sealer.SealAccess(Kit.Creds(), [Scopes.Read]);

        var opened = sealer.OpenAccess(access)!;
        Assert.Equal(("key-a", Scopes.Read), (opened.KeyId, opened.Scopes.Single()));
        Assert.Null(sealer.OpenRefresh(access));
        Assert.Null(sealer.OpenAccess(sealer.SealRefresh("key-a", Scopes.All)));
        Assert.Null(sealer.OpenAccess((access[0] == 'A' ? 'B' : 'A') + access[1..]));
        Assert.Null(new TokenSealer(options, clock).OpenAccess(access));
        clock.Now += TimeSpan.FromMinutes(10);
        Assert.Null(sealer.OpenAccess(access));
    }

    [Fact]
    public void A_configured_key_lets_tokens_survive_a_restart()
    {
        var options = Kit.Options(("TOKEN_ENCRYPTION_KEY", Kit.Secret(9)));
        var token = new TokenSealer(options, TimeProvider.System).SealAccess(Kit.Creds(), Scopes.All);
        Assert.NotNull(new TokenSealer(options, TimeProvider.System).OpenAccess(token));
    }

    [Fact]
    public void Scopes_resolve()
    {
        Assert.Equal(Scopes.All, Scopes.Resolve(null, Scopes.All)!);
        Assert.Equal([Scopes.Read], Scopes.Resolve(Scopes.Read, Scopes.All)!);
        Assert.Null(Scopes.Resolve("admin", Scopes.All));
        Assert.Null(Scopes.Resolve(Scopes.Trade, [Scopes.Read]));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddYears(50);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
