using Amazon.Runtime;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace BuildingOS.IntegrationTest.Common.Fixtures;

// Backed by RustFS (rustfs/rustfs), not MinIO — minio/minio was delisted from Docker Hub and
// quay.io, so `Testcontainers.Minio`'s MinioBuilder (which pulls minio/minio) can no longer start.
// Mirrors the same image/env/health config as building-os.minio in docker-compose.oss.yaml (#490).
public class MinioFixture : IAsyncLifetime
{
    /// <summary>
    /// The RustFS image the compose file pins (#492: 1.0.1+ carries the x-amz-expiration fix that makes
    /// lifecycle rules usable). <c>RUSTFS_TEST_IMAGE</c> overrides it, e.g. to show a regression test fails
    /// on <c>rustfs/rustfs:1.0.0</c>.
    /// </summary>
    public const string DefaultImage = "rustfs/rustfs:1.0.7";

    private const string AccessKey = "minioadmin";
    private const string SecretKey = "minioadmin";
    private const int S3Port = 9000;

    private readonly IContainer _container;

    public MinioFixture() : this(new Dictionary<string, string>()) { }

    /// <param name="extraEnvironment">Additional RustFS environment, e.g. the lifecycle test knobs.</param>
    protected MinioFixture(IReadOnlyDictionary<string, string> extraEnvironment)
    {
        var image = Environment.GetEnvironmentVariable("RUSTFS_TEST_IMAGE");
        var builder = new ContainerBuilder()
            .WithImage(string.IsNullOrWhiteSpace(image) ? DefaultImage : image)
            .WithEnvironment("RUSTFS_VOLUMES", "/data")
            .WithEnvironment("RUSTFS_ADDRESS", $"0.0.0.0:{S3Port}")
            .WithEnvironment("RUSTFS_ACCESS_KEY", AccessKey)
            .WithEnvironment("RUSTFS_SECRET_KEY", SecretKey);
        foreach (var (name, value) in extraEnvironment)
            builder = builder.WithEnvironment(name, value);
        _container = builder
            .WithPortBinding(S3Port, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(S3Port).ForPath("/health")))
            .Build();
    }

    public IAmazonS3 S3Client { get; private set; } = null!;

    private string ConnectionString =>
        $"http://{_container.Hostname}:{_container.GetMappedPublicPort(S3Port)}";

    public IAmazonS3 CreateS3Client() => new AmazonS3Client(
        AccessKey,
        SecretKey,
        new AmazonS3Config
        {
            ServiceURL = ConnectionString,
            ForcePathStyle = true,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        });

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        S3Client = CreateS3Client();
    }

    public async Task DisposeAsync()
    {
        S3Client?.Dispose();
        await _container.DisposeAsync();
    }
}
