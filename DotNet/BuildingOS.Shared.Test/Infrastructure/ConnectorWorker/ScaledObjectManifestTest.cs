using System.Text.RegularExpressions;
using BuildingOS.ConnectorWorker.Startup;
using BuildingOS.Shared.Infrastructure.Messaging;

namespace BuildingOS.Shared.Test.Infrastructure.ConnectorWorker;

/// <summary>
/// #631: the KEDA ScaledObject watched a stream (<c>building-os-raw</c>) and consumers (<c>hvacreader</c> …) that do
/// not exist, so its lag triggers never fired. These pin the manifest to the implementation: the stream the raw
/// subjects resolve to, and exactly the durables every ingest worker registers (#697 review: optional ones block
/// scale-in when their consumer is absent).
/// </summary>
public class ScaledObjectManifestTest
{
    private static readonly string[] Lines = File.ReadAllLines(ManifestPath())
        .Where(l => !l.TrimStart().StartsWith('#'))
        .ToArray();

    private static IEnumerable<string> Values(string key) => Lines
        .Select(l => Regex.Match(l, $@"^\s*{key}:\s*""?([^""\s]+)""?\s*$"))
        .Where(m => m.Success)
        .Select(m => m.Groups[1].Value);

    [Fact]
    public void LagTriggers_WatchTheStreamTheRawSubjectsLiveIn()
    {
        var expected = NatsStreamTopology.ResolveOrThrow("building-os.raw.hvac").StreamName;

        var streams = Values("stream").Distinct().ToArray();

        Assert.Equal([expected], streams);
    }

    [Fact]
    public void LagTriggers_NameExactlyTheAlwaysRegisteredDurables()
    {
        // A trigger on a durable that is not registered (mqtt / hono without their ingress) errors on every poll, and
        // one failing external metric stops the HPA from scaling in — so the active triggers are exactly the durables
        // every ingest worker registers.
        var consumers = Values("consumer").ToArray();

        Assert.Equal(consumers.Length, consumers.Distinct().Count());
        Assert.Equal(RawConnectorDurables.AlwaysRegistered.Order(), consumers.Order());
    }

    [Fact]
    public void OptionalDurables_ShipAsCommentedTriggers()
    {
        var commented = File.ReadAllLines(ManifestPath())
            .Select(l => Regex.Match(l, @"^\s*#\s*consumer:\s*""?([^""\s]+)""?\s*$"))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value);

        Assert.Equal(RawConnectorDurables.Optional.Order(), commented.Order());
    }

    [Fact]
    public void DeploymentComesBeforeTheScaledObject()
    {
        // KEDA's admission webhook rejects a ScaledObject whose target does not exist yet: with the ScaledObject
        // first, the first `kubectl apply -f` of this file fails.
        var deployment = Array.FindIndex(Lines, l => l.Trim() == "kind: Deployment");
        var scaledObject = Array.FindIndex(Lines, l => l.Trim() == "kind: ScaledObject");

        Assert.True(deployment >= 0 && scaledObject >= 0);
        Assert.True(deployment < scaledObject, "Deployment must precede the ScaledObject");
    }

    [Fact]
    public void ScalesTheIngestRoleOnly()
    {
        // The first `name:` after each anchor: the ScaledObject's target, and the Deployment's own name.
        string NameAfter(string anchor) => Lines.SkipWhile(l => !l.Contains(anchor))
            .Select(l => Regex.Match(l, @"^\s*name:\s*""?([^""\s]+)""?\s*$"))
            .First(m => m.Success).Groups[1].Value;

        Assert.Equal(NameAfter("kind: Deployment"), NameAfter("scaleTargetRef:"));

        var role = Lines.SkipWhile(l => !l.Contains("name: WORKER_ROLE")).Skip(1).First();
        Assert.Matches(@"value:\s*""ingest""", role);
    }

    private static string ManifestPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "kubernetes", "keda", "connector-worker-scaledobject.yaml");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"kubernetes/keda/connector-worker-scaledobject.yaml not found above {AppContext.BaseDirectory}");
    }
}
