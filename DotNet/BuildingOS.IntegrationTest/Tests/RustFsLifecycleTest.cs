using Amazon.S3;
using Amazon.S3.Model;
using BuildingOS.IntegrationTest.Collections;
using BuildingOS.IntegrationTest.Common;
using BuildingOS.IntegrationTest.Common.Fixtures;
using BuildingOS.Shared.Infrastructure.Telemetry.ParquetLake;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BuildingOS.IntegrationTest.Tests;

/// <summary>
/// #492: RustFS 1.0.0 answered every Put/Get/Head on a bucket that had any lifecycle rule with a malformed
/// <c>x-amz-expiration</c> header, so the AWS SDK threw and the lake writer stalled — which is why
/// <c>LAKE_RETENTION_DAYS</c> had to stay 0. These pin the fixed behaviour on the pinned image. Run them with
/// <c>RUSTFS_TEST_IMAGE=rustfs/rustfs:1.0.0</c> to see them fail.
/// </summary>
[Collection(Names.Minio)]
public class RustFsLifecycleTest : IntegrationTestBase
{
    private readonly IAmazonS3 _s3;

    public RustFsLifecycleTest(MinioFixture fixture) => _s3 = fixture.S3Client;

    [Fact]
    public async Task ObjectIo_Works_WhileALifecycleRuleIsSet()
    {
        var bucket = await CreateBucketAsync("ilm-io");
        await PutRetentionRuleAsync(bucket, days: 365);

        await _s3.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = "a/b.txt", ContentBody = "hello" });
        var head = await _s3.GetObjectMetadataAsync(bucket, "a/b.txt");
        using var get = await _s3.GetObjectAsync(bucket, "a/b.txt");
        using var reader = new StreamReader(get.ResponseStream);

        Assert.Equal(5, head.ContentLength);
        Assert.Equal("hello", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Head_ReportsTheRulesExpiry_AsAnHttpDate()
    {
        var bucket = await CreateBucketAsync("ilm-header");
        await PutRetentionRuleAsync(bucket, days: 365);
        await _s3.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = "k", ContentBody = "x" });

        var head = await _s3.GetObjectMetadataAsync(bucket, "k");

        // The SDK only fills Expiration when x-amz-expiration parses (expiry-date="<HTTP-date>", rule-id="…").
        Assert.NotNull(head.Expiration);
        Assert.Equal(LakeRetentionLifecycle.RuleId, head.Expiration.RuleId);
        var expected = head.LastModified!.Value.ToUniversalTime().AddDays(365);
        // S3 rounds the expiry up to the next midnight UTC.
        Assert.InRange(head.Expiration.ExpiryDate.ToUniversalTime(), expected, expected.AddDays(1));
    }

    [Fact]
    public async Task RetentionService_AppliesTheRule_AndZeroClearsIt()
    {
        await EnsureBucketAsync(MinioParquetLakeWriter.LakeBucket);

        await StartRetentionAsync(30);
        var applied = await _s3.GetLifecycleConfigurationAsync(MinioParquetLakeWriter.LakeBucket);
        var rule = Assert.Single(applied.Configuration.Rules);
        Assert.Equal(LakeRetentionLifecycle.RuleId, rule.Id);
        Assert.Equal(30, rule.Expiration.Days);

        await StartRetentionAsync(0);
        Assert.Empty(await RulesOrEmptyAsync(MinioParquetLakeWriter.LakeBucket));
    }

    private async Task StartRetentionAsync(int days) =>
        await new LakeRetentionHostedService(_s3, days, NullLogger<LakeRetentionHostedService>.Instance)
            .StartAsync(CancellationToken.None);

    private async Task<IReadOnlyList<LifecycleRule>> RulesOrEmptyAsync(string bucket)
    {
        try
        {
            var r = await _s3.GetLifecycleConfigurationAsync(bucket);
            return r.Configuration?.Rules ?? [];
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchLifecycleConfiguration")
        {
            return [];
        }
    }

    private Task PutRetentionRuleAsync(string bucket, int days) =>
        _s3.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
        {
            BucketName = bucket,
            Configuration = LakeRetentionLifecycle.Build(days),
        });

    private async Task<string> CreateBucketAsync(string prefix)
    {
        var bucket = $"{prefix}-{Guid.NewGuid():N}"[..Math.Min(40, prefix.Length + 33)];
        await _s3.PutBucketAsync(bucket);
        return bucket;
    }

    private async Task EnsureBucketAsync(string bucket)
    {
        try { await _s3.PutBucketAsync(bucket); }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists") { }
    }
}

/// <summary>
/// #492: a <c>LAKE_RETENTION_DAYS</c> rule does delete expired lake objects on RustFS. Uses the accelerated
/// lifecycle clock (<see cref="RustFsFastLifecycleFixture"/>: 1 day = 2 s) — the rule is the one the service
/// applies in production, only RustFS's notion of a day is shorter.
/// </summary>
public class RustFsLifecycleExpiryTest : IntegrationTestBase, IClassFixture<RustFsFastLifecycleFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(3);
    private readonly IAmazonS3 _s3;

    public RustFsLifecycleExpiryTest(RustFsFastLifecycleFixture fixture) => _s3 = fixture.S3Client;

    [Fact]
    public async Task ExpiredLakeObjects_AreDeleted_OnlyInTheBucketWithTheRule()
    {
        var lake = MinioParquetLakeWriter.LakeBucket;
        const string control = "no-retention";
        await _s3.PutBucketAsync(lake);
        await _s3.PutBucketAsync(control);

        await new LakeRetentionHostedService(_s3, 1, NullLogger<LakeRetentionHostedService>.Instance)
            .StartAsync(CancellationToken.None);
        Assert.Single((await _s3.GetLifecycleConfigurationAsync(lake)).Configuration.Rules);

        var keys = new[] { "building=B1/date=2026-01-01/hour=00/part-1.parquet", "building=B2/date=2026-01-01/hour=01/part-2.parquet" };
        foreach (var key in keys)
        {
            await _s3.PutObjectAsync(new PutObjectRequest { BucketName = lake, Key = key, ContentBody = "p" });
            await _s3.PutObjectAsync(new PutObjectRequest { BucketName = control, Key = key, ContentBody = "p" });
        }

        var started = DateTime.UtcNow;
        while (await CountAsync(lake) > 0)
        {
            Assert.True(DateTime.UtcNow - started < Deadline,
                $"lake objects still present {Deadline.TotalMinutes} min after a 1-day (= {RustFsFastLifecycleFixture.DaySeconds}s) rule");
            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(keys.Length, await CountAsync(control));
    }

    private async Task<int> CountAsync(string bucket) =>
        (await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket })).KeyCount ?? 0;
}
