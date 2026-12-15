using System.Text.RegularExpressions;
using BuildingOS.ConnectorWorker.Startup;
using BuildingOS.Shared.Infrastructure.Messaging;

namespace BuildingOS.Shared.Test.Infrastructure.ConnectorWorker;

/// <summary>
/// #631: the KEDA ScaledObject watched a stream (<c>building-os-raw</c>) and consumers (<c>hvacreader</c> …) that do
/// not exist, so its lag triggers never fired. These pin the manifest to the implementation: the stream the raw
/// subjects resolve to, and exactly the durables the raw normalizers register.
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
    public void LagTriggers_NameExactlyTheRawNormalizersDurables()
    {
        var consumers = Values("consumer").ToArray();

        Assert.Equal(consumers.Length, consumers.Distinct().Count());
        Assert.Equal(RawConnectorDurables.All.Order(), consumers.Order());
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
