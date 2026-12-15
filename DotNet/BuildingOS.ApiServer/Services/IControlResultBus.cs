using BuildingOs.ApiServer.Protos;
using System.Threading.Channels;

namespace BuildingOs.ApiServer.Services;

/// <summary>
/// Abstracts result delivery for the gRPC streaming layer (backed by NATS subscriptions in OSS mode).
/// </summary>
public interface IControlResultBus
{
    /// <summary>
    /// Subscribes to a control's outcome before its command is published (POST), so a fast answer is not missed.
    /// The prepared outcome is kept for the retention period, whether or not anyone is waiting (#693).
    /// </summary>
    Task PrepareAsync(string controlId, CancellationToken cancellationToken);

    /// <summary>
    /// A reader of the control's outcome: everything already received first (replayed), then what follows —
    /// the gateway's answer and, after a success, the confirmation (#637). Every call gets its own reader, so a
    /// <c>WaitForResult</c> called again sees the same events (#693). Pair with <see cref="LeaveAsync"/>.
    /// </summary>
    Task<ChannelReader<ControlResultEvent>> SubscribeAsync(string controlId, CancellationToken cancellationToken);

    bool Publish(string controlId, ControlResultEvent evt);

    /// <summary>
    /// The waiter holding <paramref name="reader"/> is done. Does <b>not</b> discard the outcome (#693): a prepared one
    /// stays for the retention period so the client can call again.
    /// </summary>
    Task LeaveAsync(string controlId, ChannelReader<ControlResultEvent> reader);

    /// <summary>Discards the control's outcome now — for a command that was never sent (the POST failed).</summary>
    Task UnsubscribeAsync(string controlId);
}
