namespace BuildingOS.Shared.Infrastructure.Gateway;

/// <summary>Outcome of the gateway-identity check (#296).</summary>
public enum GatewayIdentityDecision
{
    /// <summary>Accept: enforcement off, or the trusted header matches the claimed gateway_id.</summary>
    Allow,

    /// <summary>Reject: enforcement on but no trusted gateway id was injected by the ingress.</summary>
    RejectMissingIdentity,

    /// <summary>Reject: enforcement on and the trusted gateway id differs from the claimed gateway_id.</summary>
    RejectMismatch,
}

/// <summary>
/// Pure decision for binding the <c>gateway_id</c> a gRPC peer claims to the gateway identity
/// the mTLS ingress verified (#296). Kept side-effect-free so it is exhaustively unit-tested; the
/// service layer maps the decision to a skip + metric (ingress) or a refused stream (egress).
/// </summary>
public static class GatewayIdentityPolicy
{
    /// <param name="enforce">Whether identity binding is required (false ⇒ legacy provenance-only).</param>
    /// <param name="trustedGatewayId">Gateway id from the ingress trusted header (null when absent).</param>
    /// <param name="claimedGatewayId">The gateway_id the frame / Hello claims (already validated non-empty).</param>
    public static GatewayIdentityDecision Check(bool enforce, string? trustedGatewayId, string claimedGatewayId)
    {
        if (!enforce) return GatewayIdentityDecision.Allow;
        if (string.IsNullOrWhiteSpace(trustedGatewayId)) return GatewayIdentityDecision.RejectMissingIdentity;
        return string.Equals(trustedGatewayId, claimedGatewayId, StringComparison.Ordinal)
            ? GatewayIdentityDecision.Allow
            : GatewayIdentityDecision.RejectMismatch;
    }
}
