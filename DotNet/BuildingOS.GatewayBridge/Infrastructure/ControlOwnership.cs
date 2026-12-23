using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace BuildingOS.GatewayBridge.Infrastructure;

/// <summary>Which gateway each control command was sent to, shared by the bridge replicas.</summary>
public interface IControlOwnerStore
{
    Task PutAsync(Guid controlId, string gatewayId, CancellationToken cancellationToken);

    /// <summary>The gateway the command was sent to, or null when it is not known (never sent, or expired).</summary>
    Task<string?> GetAsync(Guid controlId, CancellationToken cancellationToken);
}

/// <summary>
/// Remembers which gateway each command was sent to, so that only that gateway can report its result: the
/// <c>control_id</c> in a <c>ControlResult</c> is chosen by the peer, and the result subject does not name a gateway.
///
/// This replica's own memory answers first. <paramref name="shared"/> covers a gateway that received the command
/// through another replica (or before a restart) and reports after reconnecting here. Writing it never delays the
/// command; when it cannot be read, the result is treated as not owned.
/// </summary>
public sealed class ControlOwnership(IControlOwnerStore? shared = null, ILogger<ControlOwnership>? logger = null) : IDisposable
{
    /// <summary>How long after the command its result is still accepted.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private static readonly TimeSpan SharedTimeout = TimeSpan.FromSeconds(3);

    private readonly ILogger _logger = logger ?? NullLogger<ControlOwnership>.Instance;
    private readonly MemoryCache _owners = new(new MemoryCacheOptions());

    /// <summary>Call before the command goes down the stream: the result may come back at once.</summary>
    public void Record(Guid controlId, string gatewayId)
    {
        _owners.Set(controlId, gatewayId, Retention);
        if (shared is not null) _ = ShareAsync(shared, controlId, gatewayId);
    }

    public async Task<bool> IsOwnedByAsync(Guid controlId, string gatewayId, CancellationToken cancellationToken)
    {
        if (!_owners.TryGetValue(controlId, out string? owner) && shared is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SharedTimeout);
            try
            {
                owner = await shared.GetAsync(controlId, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not read which gateway control {ControlId} was sent to", controlId);
            }
        }
        return string.Equals(owner, gatewayId, StringComparison.Ordinal);
    }

    private async Task ShareAsync(IControlOwnerStore store, Guid controlId, string gatewayId)
    {
        using var timeout = new CancellationTokenSource(SharedTimeout);
        try
        {
            await store.PutAsync(controlId, gatewayId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not share the gateway of control {ControlId}: its result is lost if the gateway reconnects to another replica first",
                controlId);
        }
    }

    public void Dispose() => _owners.Dispose();
}
