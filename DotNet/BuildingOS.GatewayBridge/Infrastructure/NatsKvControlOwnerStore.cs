using System.Text;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace BuildingOS.GatewayBridge.Infrastructure;

/// <summary>NATS KV bucket <c>control-owner</c>: control id → gateway id, expiring after <see cref="ControlOwnership.Retention"/>.</summary>
public sealed class NatsKvControlOwnerStore(INatsJSContext js) : IControlOwnerStore
{
    private const string BucketName = "control-owner";

    private INatsKVStore? _kv;

    // Creating an existing bucket with the same configuration is a no-op, so concurrent first calls need no lock.
    private async Task<INatsKVStore> GetKvAsync(CancellationToken ct)
        => _kv ??= await new NatsKVContext(js).CreateStoreAsync(
            new NatsKVConfig(BucketName) { History = 1, MaxAge = ControlOwnership.Retention }, ct).ConfigureAwait(false);

    public async Task PutAsync(Guid controlId, string gatewayId, CancellationToken cancellationToken)
    {
        var kv = await GetKvAsync(cancellationToken).ConfigureAwait(false);
        await kv.PutAsync(controlId.ToString(), Encoding.UTF8.GetBytes(gatewayId), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string?> GetAsync(Guid controlId, CancellationToken cancellationToken)
    {
        var kv = await GetKvAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = await kv.GetEntryAsync<byte[]>(controlId.ToString(), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return entry.Value is { } value ? Encoding.UTF8.GetString(value) : null;
        }
        catch (NatsKVKeyNotFoundException)
        {
            return null;
        }
    }
}
