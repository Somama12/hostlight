using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Docker.DotNet.Models;
using Google.Protobuf;
using Hostlight.ControlPlane;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Testcontainers.ClickHouse;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Hostlight.IntegrationTests.Databases))]

namespace Hostlight.IntegrationTests;

/// <summary>Real PostgreSQL and ClickHouse containers, shared by all tests in the run.</summary>
public sealed class Databases : IAsyncLifetime
{
    public const string ClickHouseImage = "clickhouse/clickhouse-server:26.8";
    public const string PostgresImage = "postgres:18-alpine";

    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder(PostgresImage).Build();

    // The open-file limit is lowered so the container also starts in sandboxes that cap it at 20,000.
    public ClickHouseContainer ClickHouse { get; } = new ClickHouseBuilder(ClickHouseImage)
        .WithCreateParameterModifier(p => p.HostConfig!.Ulimits = [new Ulimit { Name = "nofile", Soft = 20000, Hard = 20000 }])
        .Build();

    public Uri ClickHouseUrl => new($"http://{ClickHouse.Hostname}:{ClickHouse.GetMappedPublicPort(8123)}");

    public async ValueTask InitializeAsync() => await Task.WhenAll(Postgres.StartAsync(), ClickHouse.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await Postgres.DisposeAsync();
        await ClickHouse.DisposeAsync();
    }
}

/// <summary>The real server in-process, wired to the test containers.</summary>
public sealed class HostlightApp(Databases db, string clickHouseDatabase, Uri? clickHouseUrlOverride = null, bool migrate = true,
    string? postgresOverride = null, string? webRoot = null, IReadOnlyDictionary<string, string>? settings = null,
    Action<IServiceCollection>? services = null)
    : WebApplicationFactory<Program>
{
    public const string SetupCodeValue = "TEST-SETU-P000";
    public const string Password = "correct horse battery";
    private static int _userCounter;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Postgres", postgresOverride ?? db.Postgres.GetConnectionString());
        builder.UseSetting("ClickHouse:Url", (clickHouseUrlOverride ?? db.ClickHouseUrl).ToString());
        builder.UseSetting("ClickHouse:User", "clickhouse");
        builder.UseSetting("ClickHouse:Password", "clickhouse");
        builder.UseSetting("ClickHouse:Database", clickHouseDatabase);
        builder.UseSetting("ClickHouse:Timeout", "00:00:05");
        builder.UseSetting("Startup:MigrateOnStart", migrate ? "true" : "false");
        builder.UseSetting("Auth:SetupCode", SetupCodeValue);
        builder.UseSetting("Auth:RateLimitPerMinute", "10000");
        // Alert evaluation and dispatch run only where a test drives them (AlertingTests).
        builder.UseSetting("Alerting:Enabled", "false");
        foreach (var (k, v) in settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(k, v);
        }
        if (webRoot is not null)
        {
            builder.UseWebRoot(webRoot);
        }
        if (services is not null)
        {
            builder.ConfigureTestServices(services);
        }
    }

    /// <summary>A connection string for a separate, empty database on the shared PostgreSQL container.</summary>
    public static string FreshPostgres(Databases db, string database) =>
        new Npgsql.NpgsqlConnectionStringBuilder(db.Postgres.GetConnectionString()) { Database = database }.ConnectionString;

    /// <summary>Creates a user directly in the database and returns its unique name.</summary>
    public async Task<string> CreateUserAsync(string role = Roles.Viewer, string? prefix = null)
    {
        var name = $"{prefix ?? role}-{Interlocked.Increment(ref _userCounter)}-{Guid.NewGuid():N}"[..40];
        await using var scope = Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<UserService>().CreateUserAsync(name, null, Password, role);
        Assert.IsType<UserChangeResult.Success>(result);
        return name;
    }

    /// <summary>A client whose cookie jar holds a session for a new user with the given role.</summary>
    public async Task<HttpClient> CreateSignedInClientAsync(string role = Roles.Viewer)
    {
        var name = await CreateUserAsync(role);
        var client = CreateClient();
        using var resp = await LoginAsync(client, name, Password);
        resp.EnsureSuccessStatusCode();
        return client;
    }

    public static Task<HttpResponseMessage> LoginAsync(HttpClient client, string userName, string password) =>
        PostAsync(client, "/api/v1/auth/login", new { user_name = userName, password });

    /// <summary>POST JSON the way the web UI does (with the client header).</summary>
    public static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        return client.SendAsync(msg);
    }

    public async Task<string> CreateTokenAsync(TimeSpan? ttl = null, int? maxUses = null)
    {
        await using var scope = Services.CreateAsyncScope();
        var (token, _) = await scope.ServiceProvider.GetRequiredService<AgentService>().CreateEnrollmentTokenAsync(ttl ?? TimeSpan.FromHours(1), maxUses, "test");
        return token;
    }

    public async Task<(Guid AgentId, string Key)> EnrollAsync(string machineId, string hostName = "test-host")
    {
        var token = await CreateTokenAsync();
        using var client = CreateClient();
        var resp = await client.PostAsJsonAsync("/api/v1/agents/enroll", new
        {
            token,
            agent_version = "1.0.0-test",
            host = new { host_name = hostName, machine_id = machineId, os_type = "linux", os_description = "Test OS 1", logical_cpus = 2, memory_bytes = 1024 },
        });
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        return (Guid.Parse(body!["agent_id"]), body["agent_key"]);
    }

    public Task<string> QueryAsync(string sql, Dictionary<string, string>? parameters = null) =>
        Services.GetRequiredService<ClickHouseClient>().ExecuteAsync(sql, parameters);

    /// <summary>Number of stored samples whose series carries test.case = testCase.</summary>
    public async Task<int> CountSamplesAsync(string testCase)
    {
        var s = await QueryAsync(
            "SELECT count() FROM metric_samples WHERE series_id IN (SELECT series_id FROM metric_series WHERE labels['test.case'] = {c:String})",
            new() { ["c"] = testCase });
        return int.Parse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }
}

public static class Otlp
{
    public static KeyValue Kv(string k, string v) => new() { Key = k, Value = new AnyValue { StringValue = v } };

    /// <summary>A request shaped like the agent's: CPU utilization gauge plus a network counter.</summary>
    public static ExportMetricsServiceRequest HostRequest(string testCase, DateTimeOffset at, int hosts = 1)
    {
        var req = new ExportMetricsServiceRequest();
        for (var h = 0; h < hosts; h++)
        {
            var rm = new ResourceMetrics { Resource = new Resource() };
            rm.Resource.Attributes.Add(Kv("host.name", $"host-{h}"));
            rm.Resource.Attributes.Add(Kv("test.case", testCase));
            var gauge = new Gauge();
            foreach (var mode in new[] { "user", "system", "idle" })
            {
                gauge.DataPoints.Add(new NumberDataPoint { AsDouble = 0.3, TimeUnixNano = Nanos(at), Attributes = { Kv("cpu.mode", mode) } });
            }
            var sum = new Sum { IsMonotonic = true, AggregationTemporality = AggregationTemporality.Cumulative };
            sum.DataPoints.Add(new NumberDataPoint { AsInt = 1000, StartTimeUnixNano = Nanos(at.AddHours(-1)), TimeUnixNano = Nanos(at), Attributes = { Kv("network.io.direction", "receive") } });
            var sm = new ScopeMetrics { Scope = new InstrumentationScope { Name = "test" } };
            sm.Metrics.Add(new Metric { Name = "system.cpu.utilization", Unit = "1", Gauge = gauge });
            sm.Metrics.Add(new Metric { Name = "system.network.io", Unit = "By", Sum = sum });
            rm.ScopeMetrics.Add(sm);
            req.ResourceMetrics.Add(rm);
        }
        return req;
    }

    public static ulong Nanos(DateTimeOffset t) => (ulong)t.ToUnixTimeMilliseconds() * 1_000_000UL;

    public static HttpRequestMessage Post(ExportMetricsServiceRequest req, string key, string? batchId = null, bool gzip = true)
    {
        var raw = req.ToByteArray();
        byte[] body = raw;
        if (gzip)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(raw);
            }
            body = ms.ToArray();
        }
        var msg = new HttpRequestMessage(HttpMethod.Post, "/v1/metrics") { Content = new ByteArrayContent(body) };
        msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        if (gzip)
        {
            msg.Content.Headers.ContentEncoding.Add("gzip");
        }
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (batchId is not null)
        {
            msg.Headers.Add("X-Hostlight-Batch-Id", batchId);
        }
        return msg;
    }
}
