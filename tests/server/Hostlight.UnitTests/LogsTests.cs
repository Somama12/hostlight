using Google.Protobuf;
using Hostlight.Domain;
using Hostlight.Ingestion;
using Hostlight.Query;
using Hostlight.Storage.ClickHouse;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Hostlight.UnitTests;

public class LogQueryParserTests
{
    private static LogFilter Parse(string q, LogFilter? baseFilter = null)
    {
        Assert.True(LogQueryParser.TryParse(q, baseFilter ?? new LogFilter(), out var f, out var error), error);
        return f;
    }

    [Fact]
    public void Words_phrases_and_exclusions()
    {
        var f = Parse("timeout \"connection refused\" -healthcheck -\"GET /ping\"");
        Assert.Equal(["timeout", "connection refused"], f.Terms);
        Assert.Equal(["healthcheck", "GET /ping"], f.ExcludedTerms);
    }

    [Fact]
    public void Field_filters_and_attributes()
    {
        var f = Parse("host:web-1 service:nginx source:/var/log/syslog level:warn @systemd.unit:nginx.service -@env:dev \"@http.code:500\"");
        Assert.Equal(["web-1"], f.HostNames);
        Assert.Equal(["nginx"], f.Services);
        Assert.Equal(["/var/log/syslog"], f.Sources);
        Assert.Equal(LogSeverity.Warn, f.MinSeverity);
        Assert.Equal([new AttributeCondition("systemd.unit", "nginx.service", false), new AttributeCondition("env", "dev", true)], f.Attributes);
        Assert.Equal(["@http.code:500"], f.Terms);
    }

    [Fact]
    public void Urls_and_unknown_keys_stay_text_and_quoted_values_work()
    {
        var f = Parse("http://example.com/a error: service:\"my api\"");
        Assert.Equal(["http://example.com/a", "error:"], f.Terms);
        Assert.Equal(["my api"], f.Services);
    }

    [Fact]
    public void Query_text_adds_to_the_base_filter()
    {
        var f = Parse("level:error boom", new LogFilter { HostIds = ["h1"], Services = ["a"], MinSeverity = LogSeverity.Info });
        Assert.Equal(["h1"], f.HostIds);
        Assert.Equal(["a"], f.Services);
        Assert.Equal(LogSeverity.Error, f.MinSeverity);
    }

    [Theory]
    [InlineData("level:loud", "not a level")]
    [InlineData("a b c d e f g h i j k", "at most 10")]
    public void Invalid_queries_explain_why(string q, string expected)
    {
        Assert.False(LogQueryParser.TryParse(q, new LogFilter(), out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Overlong_term_is_refused() =>
        Assert.False(LogQueryParser.TryParse(new string('x', 257), new LogFilter(), out _, out _));
}

public class LogFilterTests
{
    private static LogRow Row(string body = "Connection REFUSED", byte sev = LogSeverity.Error, string service = "api",
        IReadOnlyList<KeyValuePair<string, string>>? attrs = null) => new()
        {
            TenantId = "default",
            TimeNanos = 1,
            ObservedNanos = 1,
            RecordId = 1,
            HostId = "h1",
            HostName = "web-1",
            ServiceName = service,
            Source = "/var/log/a.log",
            SeverityNumber = sev,
            SeverityText = "ERROR",
            Body = body,
            Attributes = attrs ?? [new("systemd.unit", "api.service")],
        };

    [Theory]
    [InlineData("refused", true)]
    [InlineData("REFUSED connection", true)]
    [InlineData("fuse", true)]
    [InlineData("-refused", false)]
    [InlineData("\"connection refused\"", true)]
    [InlineData("\"refused connection\"", false)]
    [InlineData("level:error", true)]
    [InlineData("level:fatal", false)]
    [InlineData("service:api", true)]
    [InlineData("service:web", false)]
    [InlineData("host:web-1", true)]
    [InlineData("source:/var/log/a.log", true)]
    [InlineData("@systemd.unit:api.service", true)]
    [InlineData("@systemd.unit:db.service", false)]
    [InlineData("-@systemd.unit:api.service", false)]
    [InlineData("@missing:x", false)]
    [InlineData("-@missing:x", true)]
    public void In_memory_matching_follows_the_search_rules(string q, bool expected)
    {
        Assert.True(LogQueryParser.TryParse(q, new LogFilter(), out var f, out _));
        Assert.Equal(expected, f.Matches(Row()));
    }

    [Fact]
    public void Host_id_filter_and_unknown_severity()
    {
        Assert.False(new LogFilter { HostIds = ["h2"] }.Matches(Row()));
        Assert.True(new LogFilter().Matches(Row(sev: 0)));
        Assert.False(new LogFilter { MinSeverity = LogSeverity.Trace }.Matches(Row(sev: 0)));
    }
}

public class LogSqlTests
{
    [Fact]
    public void Filter_values_are_parameters_never_sql()
    {
        Assert.True(LogQueryParser.TryParse("x' OR 1=1 -- @k:v\\ level:warn", new LogFilter { HostIds = ["a"], Services = ["s1", "s2"] }, out var f, out _));
        var p = new Dictionary<string, string>();
        var sql = LogSql.Where("default", f, 1, 2, p);
        Assert.DoesNotContain("OR 1=1", sql, StringComparison.Ordinal);
        Assert.Contains("host_id IN ({h0:String})", sql, StringComparison.Ordinal);
        Assert.Contains("service_name IN ({s0:String}, {s1:String})", sql, StringComparison.Ordinal);
        Assert.Contains("body ILIKE {t0:String}", sql, StringComparison.Ordinal);
        Assert.Contains("attributes[{ak0:String}] = {av0:String}", sql, StringComparison.Ordinal);
        Assert.Contains("severity_number >= {min_sev:UInt8}", sql, StringComparison.Ordinal);
        Assert.Equal("%x'%", p["t0"]);
        Assert.Equal("v\\\\", p["av0"]); // backslash escaped for the parameter format
    }

    [Theory]
    [InlineData("100%", "%100\\%%")]
    [InlineData("a_b", "%a\\_b%")]
    [InlineData("C:\\x", "%C:\\\\x%")]
    public void Like_patterns_escape_wildcards(string term, string expected) => Assert.Equal(expected, LogSql.LikePattern(term));

    [Fact]
    public void Parameter_escaping_handles_control_characters() =>
        Assert.Equal("a\\tb\\nc\\\\d", ClickHouseClient.EscapeParam("a\tb\nc\\d"));
}

public class LogApiShapeTests
{
    [Fact]
    public void Cursor_round_trips_and_rejects_garbage()
    {
        var c = new LogCursor(1_796_537_237_123_456_789, ulong.MaxValue);
        Assert.Equal(c, LogCursor.Decode(c.Encode()));
        Assert.Null(LogCursor.Decode("!!"));
        Assert.Null(LogCursor.Decode("bm9wZQ"));
    }

    [Fact]
    public void Times_keep_nanoseconds() =>
        Assert.Equal("2026-12-06T06:00:00.000000123Z", LogRecordView.FormatNanos(1_796_536_800_000_000_123));

    [Theory]
    [InlineData(15, 15)]
    [InlineData(60, 60)]
    [InlineData(360, 600)]
    [InlineData(1440, 1800)]
    [InlineData(10080, 10800)]
    public void Histogram_has_about_sixty_bars(int minutes, int stepSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(stepSeconds), Histogram.Step(TimeSpan.FromMinutes(minutes)));

    [Theory]
    [InlineData(0, "unknown")]
    [InlineData(1, "trace")]
    [InlineData(8, "debug")]
    [InlineData(9, "info")]
    [InlineData(16, "warn")]
    [InlineData(17, "error")]
    [InlineData(24, "fatal")]
    public void Levels_follow_opentelemetry_ranges(int number, string level) => Assert.Equal(level, LogSeverity.LevelOf(number));

    [Theory]
    [InlineData("warning", 13)]
    [InlineData("Err", 17)]
    [InlineData("crit", 21)]
    [InlineData("notice", 9)]
    [InlineData("whatever", 0)]
    public void Severity_text_is_mapped(string text, int expected) => Assert.Equal(expected, LogSeverity.FromText(text));
}

public class OtlpLogsConverterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-06T06:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly IngestPrincipal Agent = new("default", Guid.Parse("01a249fd-0000-7000-8000-000000000001"));

    private static ExportLogsServiceRequest Req(params LogRecord[] records)
    {
        var rl = new ResourceLogs { Resource = new Resource() };
        rl.Resource.Attributes.Add(new KeyValue { Key = "host.name", Value = new AnyValue { StringValue = "web-1" } });
        var sl = new ScopeLogs();
        sl.LogRecords.AddRange(records);
        rl.ScopeLogs.Add(sl);
        return new ExportLogsServiceRequest { ResourceLogs = { rl } };
    }

    private static ulong Ns(DateTimeOffset t) => (ulong)t.ToUnixTimeMilliseconds() * 1_000_000UL;

    [Fact]
    public void Missing_time_uses_observed_time_and_text_severity_is_mapped()
    {
        var r = OtlpLogsConverter.Convert(Req(new LogRecord { ObservedTimeUnixNano = Ns(Now), SeverityText = "WARNING", Body = new AnyValue { StringValue = "x" } }),
            Agent, "tok", Now, new IngestionOptions());
        var row = Assert.Single(r.Rows);
        Assert.Equal((long)Ns(Now), row.TimeNanos);
        Assert.Equal(LogSeverity.Warn, row.SeverityNumber);
        Assert.Equal("WARNING", row.SeverityText);
        Assert.Equal(OtlpLogsConverter.UnknownService, row.ServiceName);
        Assert.Equal("otlp", row.Source);
        Assert.Equal("web-1", row.HostName);
    }

    [Fact]
    public void Long_bodies_and_attributes_are_cut_and_marked()
    {
        var rec = new LogRecord { TimeUnixNano = Ns(Now), Body = new AnyValue { StringValue = new string('a', 70_000) } };
        rec.Attributes.Add(new KeyValue { Key = "k", Value = new AnyValue { StringValue = new string('b', 3000) } });
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(rec), Agent, "tok", Now, new IngestionOptions()).Rows);
        Assert.Equal(65_536, row.Body.Length);
        Assert.Contains(new KeyValuePair<string, string>("hostlight.truncated", "true"), row.Attributes);
        Assert.Equal(2048, row.Attributes.Single(a => a.Key == "k").Value.Length);
    }

    [Fact]
    public void Structured_bodies_become_json_and_trace_ids_hex()
    {
        var body = new AnyValue { KvlistValue = new KeyValueList { Values = { new KeyValue { Key = "msg", Value = new AnyValue { StringValue = "hi" } } } } };
        var rec = new LogRecord
        {
            TimeUnixNano = Ns(Now),
            Body = body,
            TraceId = ByteString.CopyFrom(Enumerable.Range(1, 16).Select(i => (byte)i).ToArray()),
            SpanId = ByteString.CopyFrom(new byte[] { 0xab, 0, 0, 0, 0, 0, 0, 0xcd }),
            SeverityNumber = SeverityNumber.Error3,
        };
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(rec), Agent, "tok", Now, new IngestionOptions()).Rows);
        Assert.Equal("{\"msg\":\"hi\"}", row.Body);
        Assert.Equal("0102030405060708090a0b0c0d0e0f10", row.TraceId);
        Assert.Equal("ab000000000000cd", row.SpanId);
        Assert.Equal("ERROR", row.SeverityText);
    }

    private static LogRecord Line(string body, SeverityNumber sev = SeverityNumber.Unspecified, string? file = "/var/log/app.log")
    {
        var rec = new LogRecord { TimeUnixNano = Ns(Now), Body = new AnyValue { StringValue = body }, SeverityNumber = sev };
        if (file is not null)
        {
            rec.Attributes.Add(new KeyValue { Key = "log.file.path", Value = new AnyValue { StringValue = file } });
        }
        return rec;
    }

    [Fact]
    public void Json_lines_become_message_severity_and_attributes()
    {
        const string body = """{"time":"2026-12-06T06:00:00Z","level":"warn","msg":"slow request","http":{"status":503,"path":"/api"},"user_id":42,"ok":false,"tags":["a","b"],"none":null}""";
        // The agent guessed INFO from the text; the line's own level wins.
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(Line(body, SeverityNumber.Info)), Agent, "tok", Now, new IngestionOptions()).Rows);
        Assert.Equal("slow request", row.Body);
        Assert.Equal(LogSeverity.Warn, row.SeverityNumber);
        Assert.Equal("WARN", row.SeverityText);
        var a = row.Attributes.ToDictionary();
        Assert.Equal("503", a["http.status"]);
        Assert.Equal("/api", a["http.path"]);
        Assert.Equal("42", a["user_id"]);
        Assert.Equal("false", a["ok"]);
        Assert.Equal("[\"a\",\"b\"]", a["tags"]);
        Assert.Equal("2026-12-06T06:00:00Z", a["time"]);
        Assert.False(a.ContainsKey("none"));
        Assert.False(a.ContainsKey("msg"));
        Assert.False(a.ContainsKey("level"));
        Assert.Equal("/var/log/app.log", a["log.file.path"]);
    }

    [Theory]
    [InlineData("""{"level":50,"msg":"pino error"}""", "pino error", 17, "ERROR")]
    [InlineData("""{"@t":"2026-12-06T06:00:00Z","@m":"serilog","@l":"Warning"}""", "serilog", 13, "WARNING")]
    [InlineData("""{"levelname":"ERROR","message":"python"}""", "python", 17, "ERROR")]
    [InlineData("""{"event":"no message key"}""", """{"event":"no message key"}""", 0, "")]
    public void Common_json_logger_formats(string body, string message, int severity, string severityText)
    {
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(Line(body)), Agent, "tok", Now, new IngestionOptions()).Rows);
        Assert.Equal(message, row.Body);
        Assert.Equal(severity, row.SeverityNumber);
        Assert.Equal(severityText, row.SeverityText);
    }

    [Theory]
    [InlineData("plain text {not json}")]
    [InlineData("{\"broken\": ")]
    [InlineData("[1,2,3]")]
    [InlineData("{oops}")]
    public void Non_json_lines_are_left_alone(string body)
    {
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(Line(body)), Agent, "tok", Now, new IngestionOptions()).Rows);
        Assert.Equal(body, row.Body);
        Assert.Equal(["log.file.path"], row.Attributes.Select(a => a.Key));
    }

    [Fact]
    public void Record_attributes_and_sdk_severity_win_and_parsing_can_be_turned_off()
    {
        var rec = Line("""{"msg":"m","service":"from-line","level":"debug"}""", SeverityNumber.Error, file: null);
        rec.Attributes.Add(new KeyValue { Key = "service", Value = new AnyValue { StringValue = "from-sdk" } });
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(rec), Agent, "tok", Now, new IngestionOptions()).Rows);
        Assert.Equal("from-sdk", row.Attributes.Single(a => a.Key == "service").Value);
        Assert.Equal(LogSeverity.Error, row.SeverityNumber);

        var off = Assert.Single(OtlpLogsConverter.Convert(Req(Line("""{"msg":"m"}""")), Agent, "tok", Now, new IngestionOptions { ParseJsonLogs = false }).Rows);
        Assert.Equal("""{"msg":"m"}""", off.Body);
    }

    [Fact]
    public void Json_fields_respect_the_attribute_limit()
    {
        var body = "{" + string.Join(",", Enumerable.Range(0, 100).Select(i => $"\"f{i}\":{i}")) + "}";
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(Line(body)), Agent, "tok", Now, new IngestionOptions()).Rows);
        Assert.Equal(new IngestionOptions().MaxLabelsPerSeries + 1, row.Attributes.Count); // + hostlight.truncated
        Assert.Contains(new KeyValuePair<string, string>("hostlight.truncated", "true"), row.Attributes);
    }

    [Fact]
    public void Record_ids_are_deterministic_per_token_and_position()
    {
        var req = Req(new LogRecord { TimeUnixNano = Ns(Now) }, new LogRecord { TimeUnixNano = Ns(Now) });
        var a = OtlpLogsConverter.Convert(req, Agent, "tok", Now, new IngestionOptions()).Rows;
        var b = OtlpLogsConverter.Convert(req, Agent, "tok", Now, new IngestionOptions()).Rows;
        Assert.Equal(a.Select(r => r.RecordId), b.Select(r => r.RecordId));
        Assert.NotEqual(a[0].RecordId, a[1].RecordId);
    }

    [Fact]
    public void Future_records_are_rejected_with_a_reason()
    {
        var r = OtlpLogsConverter.Convert(Req(new LogRecord { TimeUnixNano = Ns(Now.AddHours(2)) }), Agent, "tok", Now, new IngestionOptions());
        Assert.Empty(r.Rows);
        Assert.Equal(1, r.Rejected);
        Assert.Contains("future", r.RejectionMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Encoded_rows_are_row_binary()
    {
        var row = Assert.Single(OtlpLogsConverter.Convert(Req(new LogRecord { TimeUnixNano = Ns(Now), Body = new AnyValue { StringValue = "x" } }),
            Agent, "tok", Now, new IngestionOptions()).Rows);
        var bytes = ClickHouseLogWriter.Encode([row]);
        Assert.Equal((byte)"default".Length, bytes[0]);
    }
}

public class LogTailHubTests
{
    private static LogRow Row(string body, string tenant = "default") => new()
    {
        TenantId = tenant,
        TimeNanos = 1,
        ObservedNanos = 1,
        RecordId = 1,
        HostId = "h",
        HostName = "h",
        ServiceName = "s",
        Source = "otlp",
        SeverityNumber = 9,
        SeverityText = "",
        Body = body,
    };

    [Fact]
    public void Subscribers_get_matching_rows_of_their_tenant_and_slow_ones_count_drops()
    {
        var hub = new LogTailHub(maxSubscribers: 2);
        using var a = hub.Subscribe("default", new LogFilter { Terms = ["boom"] })!;
        using var b = hub.Subscribe("default", new LogFilter())!;
        Assert.Null(hub.Subscribe("default", new LogFilter()));

        hub.Publish([Row("boom"), Row("fine"), Row("boom", tenant: "other")]);
        Assert.True(a.Reader.TryRead(out var r) && r.Body == "boom");
        Assert.False(a.Reader.TryRead(out _));
        Assert.Equal(2, b.Reader.Count);

        hub.Publish([.. Enumerable.Range(0, LogTailHub.QueueCapacity + 1).Select(_ => Row("boom"))]);
        Assert.Equal(1, a.Dropped);
        Assert.Equal(3, b.Dropped);
        b.Dispose();
        Assert.Equal(1, hub.SubscriberCount);
    }
}
