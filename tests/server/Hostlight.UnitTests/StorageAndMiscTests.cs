using System.IO.Compression;
using Hostlight.Domain;
using Hostlight.Ingestion;
using Hostlight.Server;
using Hostlight.Storage.ClickHouse;
using Microsoft.AspNetCore.Http;

namespace Hostlight.UnitTests;

public class StorageAndMiscTests
{
    [Fact]
    public void Sample_rows_encode_as_rowbinary()
    {
        var bytes = ClickHouseMetricWriter.EncodeSamples([new SampleRow("t", "m", 1, DateTimeOffset.FromUnixTimeMilliseconds(2), 1.0)]);
        byte[] expected =
        [
            1, (byte)'t',                // String "t"
            1, (byte)'m',                // String "m"
            1, 0, 0, 0, 0, 0, 0, 0,      // UInt64 1
            2, 0, 0, 0, 0, 0, 0, 0,      // DateTime64(3) = 2 ms
            0, 0, 0, 0, 0, 0, 0xF0, 0x3F, // Float64 1.0
        ];
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void Series_rows_encode_maps_and_long_strings()
    {
        var label = new string('x', 200); // needs a two-byte varint length
        var bytes = ClickHouseMetricWriter.EncodeSeries([new SeriesRow("t", 1, "m", "gauge", "1", true, [new("k", label)], DateTimeOffset.FromUnixTimeMilliseconds(0))]);
        var mapStart = 2 + 8 + 2 + 6 + 2 + 1;
        Assert.Equal(1, bytes[mapStart]);                   // map size
        Assert.Equal([1, (byte)'k'], bytes[(mapStart + 1)..(mapStart + 3)]);
        Assert.Equal([0xC8, 0x01], bytes[(mapStart + 3)..(mapStart + 5)]); // varint 200
        Assert.Equal(mapStart + 5 + 200 + 16, bytes.Length);
    }

    [Fact]
    public void Migrations_are_embedded_and_split_into_statements()
    {
        var m = ClickHouseMigrator.LoadMigrations();
        Assert.Equal(1, m[0].Version);
        var statements = ClickHouseMigrator.SplitStatements(m[0].Sql).ToList();
        Assert.Equal(2, statements.Count);
        Assert.All(statements, s => Assert.StartsWith("CREATE TABLE IF NOT EXISTS", s, StringComparison.Ordinal));
    }

    [Fact]
    public void Secrets_are_prefixed_random_and_hashed()
    {
        var a = Secrets.Generate(Secrets.AgentKeyPrefix);
        var b = Secrets.Generate(Secrets.AgentKeyPrefix);
        Assert.NotEqual(a, b);
        Assert.StartsWith("hlak_", a, StringComparison.Ordinal);
        Assert.Equal(5 + 43, a.Length); // 32 bytes base64url without padding
        Assert.True(Secrets.LooksLike(a, Secrets.AgentKeyPrefix));
        Assert.False(Secrets.LooksLike(a, Secrets.EnrollmentTokenPrefix));
        Assert.Equal(32, Secrets.Hash(a).Length);
        Assert.Equal(12, Secrets.Display(a).Length);
    }

    [Theory]
    [InlineData("30m", 30 * 60)]
    [InlineData("24h", 24 * 3600)]
    [InlineData("7d", 7 * 86400)]
    public void Cli_parses_durations(string s, int seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), Cli.ParseDuration(s));

    [Theory]
    [InlineData("")]
    [InlineData("10")]
    [InlineData("-1h")]
    [InlineData("5y")]
    public void Cli_rejects_bad_durations(string s) => Assert.Throws<ArgumentException>(() => Cli.ParseDuration(s));

    [Fact]
    public async Task Gzip_bombs_are_refused()
    {
        using var compressed = new MemoryStream();
        await using (var gz = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            await gz.WriteAsync(new byte[2 * 1024 * 1024], TestContext.Current.CancellationToken);
        }
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(compressed.ToArray());
        ctx.Request.Headers.ContentEncoding = "gzip";
        var limits = new IngestionOptions { MaxDecompressedBytes = 1024 * 1024 };
        await Assert.ThrowsAsync<PayloadTooLargeException>(() => OtlpHttpEndpoints.ReadBodyAsync(ctx.Request, limits, CancellationToken.None));

        ctx.Request.Body = new MemoryStream(compressed.ToArray());
        var body = await OtlpHttpEndpoints.ReadBodyAsync(ctx.Request, new IngestionOptions(), CancellationToken.None);
        Assert.Equal(2 * 1024 * 1024, body.Length);
    }
}

public class BuildVersionTests
{
    [Theory]
    [InlineData(null, "0.0.0-dev", null)]
    [InlineData("0.1.0", "0.1.0", null)]
    [InlineData("0.1.0+3f2a9c1", "0.1.0", "3f2a9c1")]
    [InlineData("0.2.0-rc.1+abc", "0.2.0-rc.1", "abc")]
    [InlineData("0.0.0-dev+", "0.0.0-dev", null)]
    public void Informational_version_splits_into_version_and_commit(string? informational, string version, string? commit) =>
        Assert.Equal((version, commit), BuildVersion.Parse(informational));
}
