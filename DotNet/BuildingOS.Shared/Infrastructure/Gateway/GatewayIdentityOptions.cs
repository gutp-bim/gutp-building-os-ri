namespace BuildingOS.Shared.Infrastructure.Gateway;

/// <summary>
/// Configuration for binding the <c>gateway_id</c> a gRPC peer claims to the gateway identity verified
/// by the mTLS-terminating ingress: each telemetry frame on GatewayIngress (#296) and the Hello on
/// GatewayEgress. The ingress puts the verified identity in a trusted header; when <see cref="Enforce"/>
/// is set, the claimed id must match it. See <see cref="TrustedGatewayIdentity"/> for the header formats.
///
/// Default is <see cref="Enforce"/> = false: there is no trusted-header injection in local/CI, so
/// enforcing there would reject every gateway. Production (behind an mTLS ingress) sets it true.
/// </summary>
public sealed class GatewayIdentityOptions
{
    /// <summary>Default trusted header name the ingress injects from the client cert identity (shared with #224 pointlist).</summary>
    public const string DefaultHeaderName = GatewayIdentityDefaults.TrustedHeaderName;

    /// <summary>When true, a claimed <c>gateway_id</c> that does not match the trusted header is rejected.</summary>
    public bool Enforce { get; init; }

    /// <summary>Trusted header name carrying the ingress-verified gateway id.</summary>
    public string HeaderName { get; init; } = DefaultHeaderName;

    /// <summary>Builds options from raw config values (env): GRPC_{INGRESS,EGRESS}_REQUIRE_GATEWAY_IDENTITY / GRPC_{INGRESS,EGRESS}_GATEWAY_ID_HEADER.</summary>
    public static GatewayIdentityOptions Parse(string? enforceRaw, string? headerRaw) => new()
    {
        Enforce = ParseEnforce(enforceRaw),
        HeaderName = string.IsNullOrWhiteSpace(headerRaw) ? DefaultHeaderName : headerRaw!.Trim(),
    };

    // Accept the common truthy conventions (true/1/yes/on) so a security toggle is not silently left
    // off by a non-canonical value; anything else (incl. unset) is false — pair with a startup log so
    // the effective state is observable.
    private static bool ParseEnforce(string? raw) => (raw?.Trim().ToLowerInvariant()) switch
    {
        "true" or "1" or "yes" or "on" => true,
        _ => false,
    };
}
