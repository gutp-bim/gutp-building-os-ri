using BuildingOs.ApiServer.Protos;
using BuildingOS.Shared.Domain.ControlFeedback;
using BuildingOS.Shared.Domain.PointControl;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingOs.ApiServer.Services;

/// <summary>
/// #693: what the audit trail already holds for one control — the gateway's answer and, after a success, the
/// confirmation — as the events <c>WaitForResult</c> sends. Each is null while it is undecided.
/// </summary>
public sealed record ControlOutcomeSnapshot(ControlResultEvent? Result, ControlResultEvent? Feedback);

/// <summary>
/// #693: reads a control's decided outcome from <c>point_control_audit</c>, so that a <c>WaitForResult</c> called
/// again — on another replica, after a restart, or after this replica dropped its in-memory copy — can still send
/// what was already decided. The live NATS subjects are core NATS and keep nothing.
/// </summary>
public interface IControlOutcomeLookup
{
    Task<ControlOutcomeSnapshot?> FindAsync(string controlId, CancellationToken cancellationToken);
}

public sealed class AuditControlOutcomeLookup(
    IServiceScopeFactory scopeFactory,
    ILogger<AuditControlOutcomeLookup> logger) : IControlOutcomeLookup
{
    /// <summary>Bounded like the audit writes: a slow database delays the replay, never hangs the stream.</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);

    public async Task<ControlOutcomeSnapshot?> FindAsync(string controlId, CancellationToken cancellationToken)
    {
        // controlId comes from the caller; only an id the API could have issued is looked up.
        if (!Guid.TryParse(controlId, out var id)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IPointControlRepository>();
            var entry = await repository.GetAuditEntryAsync(id, timeout.Token).ConfigureAwait(false);
            return entry is null ? null : ToSnapshot(controlId, entry);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Best-effort: without the audit the waiter still gets whatever the live subjects deliver.
            logger.LogWarning(ex, "Control outcome of {ControlId} could not be read from the audit", controlId);
            return null;
        }
    }

    /// <summary>Pure mapping of an audit row to the events the stream sends (same shape as the live ones).</summary>
    public static ControlOutcomeSnapshot ToSnapshot(string controlId, PointControlAuditEntry entry)
    {
        var status = PointControlAuditSerializer.ReadStatus(entry.Result);
        ControlResultEvent? result = status switch
        {
            "success" => new() { ControlId = controlId, Result = ControlResult.Success },
            "failed" => new() { ControlId = controlId, Result = ControlResult.Failed },
            _ => null,
        };
        if (result is not null)
            result.Response = PointControlAuditSerializer.ReadResponse(entry.Result) ?? string.Empty;

        // A confirmation follows only a success, and only once it is decided (pending is not an outcome).
        ControlResultEvent? feedback = result?.Result == ControlResult.Success
            && entry.FeedbackStatus is { Length: > 0 } fb
            && fb != ControlFeedbackStatuses.Pending
            ? new()
            {
                ControlId = controlId,
                Result = ControlFeedbackMessage.ToResult(fb),
                FeedbackValue = entry.FeedbackValue ?? string.Empty,
            }
            : null;
        return new ControlOutcomeSnapshot(result, feedback);
    }
}
