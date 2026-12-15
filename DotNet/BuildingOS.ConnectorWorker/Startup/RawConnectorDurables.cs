namespace BuildingOS.ConnectorWorker.Startup;

/// <summary>
/// The JetStream durable consumers the <c>raw.*</c> normalizers read <c>BUILDING_OS_RAW</c> with (#631). One list so
/// the registrations and the KEDA ScaledObject (<c>kubernetes/keda/connector-worker-scaledobject.yaml</c>, whose
/// consumer-lag triggers name them) cannot drift apart: a test checks the manifest against <see cref="All"/>.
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

    public static IReadOnlyList<string> All { get; } = [Hvac, Environmental, Electric, Bacnet, Behavior, Mqtt, Hono];
}
