namespace PolymarketMcp.Tests;

public class OptionsTests
{
    [Fact]
    public void Blank_values_mean_unset()
    {
        var o = Kit.Options(("MAX_ORDER_COST_USD", ""), ("READ_ONLY", " "), ("TOKEN_ENCRYPTION_KEY", ""));
        Assert.Null(o.MaxOrderCostUsd);
        Assert.False(o.ReadOnly);
        Assert.Null(o.TokenEncryptionKey);
    }

    [Theory]
    [InlineData("READ_ONLY", "ture")]
    [InlineData("MAX_ORDER_COST_USD", "$50")]
    [InlineData("MAX_ORDER_COST_USD", "0")]
    [InlineData("TOKEN_ENCRYPTION_KEY", "short")]
    [InlineData("MCP_TRANSPORT", "sse")]
    [InlineData("PUBLIC_BASE_URL", "example.com")]
    public void A_mistyped_setting_stops_startup(string name, string value) =>
        Assert.Contains(name, Assert.Throws<InvalidOperationException>(() => Kit.Options((name, value))).Message);
}
