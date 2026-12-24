using System.Collections.Concurrent;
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
public sealed class ControlOwnership(IControlOwnerStore? shared = null, ILogger<ControlOwnership>? logger = null) : IAsyncDisposable
{
    /// <summary>How long after the command its result is still accepted.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private static readonly TimeSpan SharedTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
    private const int Attempts = 4;

    private readonly ILogger _logger = logger ?? NullLogger<ControlOwnership>.Instance;
    private readonly MemoryCache _owners = new(new MemoryCacheOptions());
    private readonly ConcurrentDictionary<Guid, Task> _sharing = new();

    /// <summary>Call before the command goes down the stream: the result may come back at once.</summary>
    public void Record(Guid controlId, string gatewayId)
    {
        _owners.Set(controlId, gatewayId, Retention);
        if (shared is null) return;
        var sharing = ShareAsync(shared, controlId, gatewayId);
        _sharing[controlId] = sharing;
        _ = sharing.ContinueWith(_ => _sharing.TryRemove(controlId, out Task? _), TaskScheduler.Default);
    }

    /// <summary>Whether the command went to <paramref name="gatewayId"/>; null when only the shared store can tell.</summary>
    public bool? IsOwnedHere(Guid controlId, string gatewayId)
        => _owners.TryGetValue(controlId, out string? owner)
            ? string.Equals(owner, gatewayId, StringComparison.Ordinal)
            : shared is null ? false : null;

    /// <summary>
    /// Asks the shared store, for a few seconds at most. A missing entry is read again: the replica that sent the
    /// command may still be writing it.
    /// </summary>
    public async Task<bool> IsOwnedElsewhereAsync(Guid controlId, string gatewayId)
    {
        if (shared is null) return false;
        using var timeout = new CancellationTokenSource(SharedTimeout);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var owner = await shared.GetAsync(controlId, timeout.Token).ConfigureAwait(false);
                if (owner is not null || attempt == Attempts) return string.Equals(owner, gatewayId, StringComparison.Ordinal);
                await Task.Delay(RetryDelay, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read which gateway control {ControlId} was sent to", controlId);
            return false;
        }
    }

    private async Task ShareAsync(IControlOwnerStore store, Guid controlId, string gatewayId)
    {
        using var timeout = new CancellationTokenSource(SharedTimeout);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await store.PutAsync(controlId, gatewayId, timeout.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt == Attempts || timeout.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Could not share the gateway of control {ControlId}: its result is lost if the gateway reconnects to another replica first",
                    controlId);
                return;
            }
            catch (Exception)
            {
                await Task.Delay(RetryDelay, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Waits for the writes in progress (each is bounded): the gateways are about to reconnect elsewhere.</summary>
    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_sharing.Values).ConfigureAwait(false);
        _owners.Dispose();
    }
}
