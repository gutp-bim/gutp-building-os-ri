using BuildingOS.Shared.Infrastructure.Gateway;

namespace BuildingOS.Shared.Test.Infrastructure.ConnectorWorker;

public class GatewayIdentityPolicyTest
{
    [Theory]
    [InlineData("GW001")]
    [InlineData(null)]
    [InlineData("")]
    public void NotEnforced_AlwaysAllows(string? trusted)
        => Assert.Equal(GatewayIdentityDecision.Allow,
            GatewayIdentityPolicy.Check(enforce: false, trustedGatewayId: trusted, claimedGatewayId: "GW001"));

    [Fact]
    public void Enforced_Match_Allows()
        => Assert.Equal(GatewayIdentityDecision.Allow,
            GatewayIdentityPolicy.Check(enforce: true, trustedGatewayId: "GW001", claimedGatewayId: "GW001"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Enforced_NoTrustedId_RejectsMissing(string? trusted)
        => Assert.Equal(GatewayIdentityDecision.RejectMissingIdentity,
            GatewayIdentityPolicy.Check(enforce: true, trustedGatewayId: trusted, claimedGatewayId: "GW001"));

    [Fact]
    public void Enforced_Mismatch_RejectsMismatch()
        => Assert.Equal(GatewayIdentityDecision.RejectMismatch,
            GatewayIdentityPolicy.Check(enforce: true, trustedGatewayId: "GW-ATTACKER", claimedGatewayId: "GW001"));

    [Fact]
    public void Enforced_Match_IsCaseSensitive_Ordinal()
        => Assert.Equal(GatewayIdentityDecision.RejectMismatch,
            GatewayIdentityPolicy.Check(enforce: true, trustedGatewayId: "gw001", claimedGatewayId: "GW001"));

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData(" true ", true)]
    [InlineData("1", true)]
    [InlineData("yes", true)]
    [InlineData("on", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("nope", false)]
    public void OptionsParse_Enforce(string? raw, bool expected)
        => Assert.Equal(expected, GatewayIdentityOptions.Parse(raw, null).Enforce);

    [Theory]
    [InlineData(null, "X-Gateway-Id")]
    [InlineData("", "X-Gateway-Id")]
    [InlineData("  ", "X-Gateway-Id")]
    [InlineData("X-Custom-Gw", "X-Custom-Gw")]
    public void OptionsParse_HeaderName(string? raw, string expected)
        => Assert.Equal(expected, GatewayIdentityOptions.Parse(null, raw).HeaderName);
}
