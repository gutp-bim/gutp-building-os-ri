using System.Net;
using BuildingOS.Shared.Infrastructure.Gateway;

namespace BuildingOS.Shared.Test.Infrastructure.Gateway;

public class TrustedGatewayIdentityTest
{
    private const string Traefik = TrustedGatewayIdentity.TraefikCertInfoHeader;

    [Theory]
    [InlineData("Subject=\"CN=GW001\"", "GW001")]
    [InlineData("Subject=\"CN=tenant-portal:B1.x_1\"", "tenant-portal:B1.x_1")]
    [InlineData("Subject=\"CN=a+b c\"", "a+b c")]
    // The client's own certificate comes first; the rest is its chain.
    [InlineData("Subject=\"CN=GW001\",Subject=\"CN=gateway-client-ca\"", "GW001")]
    [InlineData("Subject=\"CN=GW001\",", "GW001")]
    [InlineData("Subject=\"CN=GW001\",Subject=\"CN=Acme, Inc.; Gateway CA\"", "GW001")]
    // A leaf without a CN must not take the identity of its issuer.
    [InlineData(",Subject=\"CN=GW001\"", null)]
    // Not the shape of info.subject.commonName alone: refuse rather than guess.
    [InlineData("Subject=\"O=x,CN=GW001\"", null)]
    [InlineData("Subject=\"CN=GW001,SN=1\"", null)]
    [InlineData("Subject=\"CN=GW001\";Issuer=\"CN=ca\"", null)]
    [InlineData("Subject=\"CN=GW001\",x\"", null)]
    [InlineData("Subject=\"CN=GW001\"\n", null)]
    [InlineData("Subject=\"CN=\"", null)]
    [InlineData("GW001", null)]
    public void CertInfo_ReadsTheCommonNameOfTheClientCertificate(string decoded, string? expected)
        => Assert.Equal(expected, TrustedGatewayIdentity.Resolve([WebUtility.UrlEncode(decoded)], Traefik));

    [Fact]
    public void CertInfo_SeveralHeaders_FailClosedUnlessTheyAgree()
    {
        const string gw1 = "Subject%3D%22CN%3DGW001%22";
        Assert.Equal("GW001", TrustedGatewayIdentity.Resolve([gw1, gw1], Traefik.ToLowerInvariant()));
        Assert.Null(TrustedGatewayIdentity.Resolve([gw1, "Subject%3D%22CN%3DGW002%22"], Traefik));
        Assert.Null(TrustedGatewayIdentity.Resolve([gw1, "garbage"], Traefik));
        // Folded into one value by the server: not a chain (Traefik escapes its own commas).
        Assert.Null(TrustedGatewayIdentity.Resolve([gw1 + ",Subject%3D%22CN%3DGW002%22"], Traefik));
        Assert.Null(TrustedGatewayIdentity.Resolve([], Traefik));
    }

    [Fact]
    public void OtherHeader_IsTheGatewayIdItself()
        => Assert.Equal("Subject%3D%22CN%3DGW001%22", TrustedGatewayIdentity.Resolve([" Subject%3D%22CN%3DGW001%22 ", ""], "X-Gateway-Id"));
}
