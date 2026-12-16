namespace BuildingOS.ConnectorWorker.Startup;

/// <summary>
/// The JetStream durable consumers the <c>raw.*</c> normalizers read <c>BUILDING_OS_RAW</c> with (#631). One list so
/// the registrations and the KEDA ScaledObject (<c>kubernetes/keda/connector-worker-scaledobject.yaml</c>, whose
/// consumer-lag triggers name them) cannot drift apart: a test checks the manifest against these lists.
/// </summary>
public static class RawConnectorDurables
{
    public const string Hvac = "connectorworker-hvac";
    public const string Environmental = "connectorworker-environmental";
    public const string Electric = "connectorworker-electric";
    public const string Bacnet = "connectorworker-bacnet";
    public const string Behavior = "connectorworker-behavior";
    public const string Mqtt = "connectorworker-mqtt";
    public const string Hono = "connectorworker-hono";

    /// <summary>Registered by every ingest worker, so their consumers always exist.</summary>
    public static IReadOnlyList<string> AlwaysRegistered { get; } = [Hvac, Environmental, Electric, Bacnet, Behavior];

    /// <summary>
    /// Registered only when their ingress is configured (<c>MQTT_HOST</c> / <c>HONO_AMQP_HOST</c>). A KEDA trigger on a
    /// consumer that does not exist errors on every poll, and one failing external metric stops the HPA from scaling in
    /// — so the manifest ships these triggers commented out, to be enabled with the ingress.
    /// </summary>
    public static IReadOnlyList<string> Optional { get; } = [Mqtt, Hono];

    public static IReadOnlyList<string> All { get; } = [.. AlwaysRegistered, .. Optional];
}
