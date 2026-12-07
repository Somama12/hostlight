using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Hostlight.ControlPlane;
using Hostlight.Storage.ClickHouse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Hostlight.Domain;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;

namespace Hostlight.Ingestion;

/// <summary>OTLP/HTTP receiver: POST /v1/metrics and /v1/logs, protobuf or JSON, optional gzip.</summary>
public static partial class OtlpHttpEndpoints
{
    public const string BatchIdHeader = "X-Hostlight-Batch-Id";
    private const string ProtobufType = "application/x-protobuf";
    private const string JsonType = "application/json";
    private static readonly JsonParser Json = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex BatchIdRegex();

    public static IEndpointRouteBuilder MapOtlpHttp(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/metrics", HandleMetricsAsync).DisableAntiforgery();
        app.MapPost("/v1/logs", HandleLogsAsync).DisableAntiforgery();
        return app;
    }

    private static Task<IResult> HandleMetricsAsync(HttpContext http, AgentAuthenticator auth, MetricsIngestor ingestor,
        IOptions<IngestionOptions> options, CancellationToken ct) =>
        HandleAsync(http, auth, options, ExportMetricsServiceRequest.Parser, ExportMetricsServiceRequest.Descriptor, "ExportMetricsServiceRequest",
            (principal, request, token) => ingestor.IngestAsync(principal, request, token, ct),
            result =>
            {
                var response = new ExportMetricsServiceResponse();
                if (result.Rejected > 0)
                {
                    response.PartialSuccess = new ExportMetricsPartialSuccess { RejectedDataPoints = result.Rejected, ErrorMessage = result.RejectionMessage ?? "" };
                }
                return response;
            }, ct);

    private static Task<IResult> HandleLogsAsync(HttpContext http, AgentAuthenticator auth, LogsIngestor ingestor,
        IOptions<IngestionOptions> options, CancellationToken ct) =>
        HandleAsync(http, auth, options, ExportLogsServiceRequest.Parser, ExportLogsServiceRequest.Descriptor, "ExportLogsServiceRequest",
            (principal, request, token) => ingestor.IngestAsync(principal, request, token, ct),
            result =>
            {
                var response = new ExportLogsServiceResponse();
                if (result.Rejected > 0)
                {
                    response.PartialSuccess = new ExportLogsPartialSuccess { RejectedLogRecords = result.Rejected, ErrorMessage = result.RejectionMessage ?? "" };
                }
                return response;
            }, ct);

    private static async Task<IResult> HandleAsync<TRequest>(HttpContext http, AgentAuthenticator auth, IOptions<IngestionOptions> options,
        MessageParser<TRequest> parser, Google.Protobuf.Reflection.MessageDescriptor descriptor, string typeName, Func<IngestPrincipal, TRequest, string, Task<IngestResult>> ingest,
        Func<IngestResult, IMessage> respond, CancellationToken ct)
        where TRequest : IMessage<TRequest>
    {
        IngestPrincipal? principal;
        try
        {
            principal = await auth.AuthenticateAsync(http.Request.Headers.Authorization, ct).ConfigureAwait(false);
        }
        catch (CredentialStoreUnavailableException)
        {
            return Unavailable(http, "The server cannot check credentials right now (its database is unreachable); retry later.");
        }
        if (principal is null)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.Problem(statusCode: 401, title: "Unauthorized", detail: "A valid agent key or ingest key is required (Authorization: Bearer ...).");
        }
        var mediaType = (http.Request.ContentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (mediaType is not (ProtobufType or JsonType))
        {
            return Results.Problem(statusCode: 415, title: "Unsupported media type", detail: "Use application/x-protobuf or application/json.");
        }
        var limits = options.Value;
        byte[] body;
        try
        {
            body = await ReadBodyAsync(http.Request, limits, ct).ConfigureAwait(false);
        }
        catch (PayloadTooLargeException ex)
        {
            return Results.Problem(statusCode: 413, title: "Payload too large", detail: ex.Message);
        }
        catch (InvalidDataException ex)
        {
            return Results.Problem(statusCode: 400, title: "Bad request", detail: "Body could not be decompressed: " + ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return Results.Problem(statusCode: 415, title: "Unsupported content encoding", detail: ex.Message);
        }

        TRequest request;
        try
        {
            request = mediaType == ProtobufType
                ? parser.ParseFrom(body)
                : (TRequest)Json.Parse(System.Text.Encoding.UTF8.GetString(body), descriptor);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException or FormatException)
        {
            return Results.Problem(statusCode: 400, title: "Bad request", detail: $"Body is not a valid OTLP {typeName}: " + ex.Message);
        }

        // Retries of the same batch carry the same token, so ClickHouse stores it once.
        var batchId = http.Request.Headers[BatchIdHeader].ToString();
        var token = BatchIdRegex().IsMatch(batchId)
            ? $"{principal.Id:N}-{batchId}"
            : $"{principal.Id:N}-sha256-{Convert.ToHexStringLower(SHA256.HashData(body))}";

        IngestResult result;
        try
        {
            result = await ingest(principal, request, token).ConfigureAwait(false);
        }
        catch (PayloadTooLargeException ex)
        {
            return Results.Problem(statusCode: 413, title: "Payload too large", detail: ex.Message);
        }
        catch (ClickHouseUnavailableException)
        {
            return Unavailable(http, "Telemetry storage is temporarily unavailable; retry later.");
        }

        var response = respond(result);
        return mediaType == ProtobufType
            ? Results.Bytes(response.ToByteArray(), ProtobufType)
            : Results.Text(JsonFormatter.Default.Format(response), JsonType);
    }

    private static IResult Unavailable(HttpContext http, string detail)
    {
        // 503 with Retry-After is retryable per the OTLP/HTTP specification, so senders keep the data.
        http.Response.Headers.RetryAfter = Random.Shared.Next(5, 16).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Problem(statusCode: 503, title: "Storage unavailable", detail: detail);
    }

    internal static async Task<byte[]> ReadBodyAsync(HttpRequest request, IngestionOptions limits, CancellationToken ct)
    {
        if (request.ContentLength > limits.MaxRequestBytes)
        {
            throw new PayloadTooLargeException($"request body exceeds {limits.MaxRequestBytes} bytes");
        }
        var raw = await ReadLimitedAsync(request.Body, limits.MaxRequestBytes, ct).ConfigureAwait(false);
        var encoding = request.Headers.ContentEncoding.ToString().Trim().ToLowerInvariant();
        switch (encoding)
        {
            case "" or "identity":
                return raw;
            case "gzip":
                using (var ms = new MemoryStream(raw))
                using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                {
                    return await ReadLimitedAsync(gz, limits.MaxDecompressedBytes, ct).ConfigureAwait(false);
                }
            default:
                throw new NotSupportedException($"Content-Encoding '{encoding}' is not supported; use gzip or none.");
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream s, int max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > max)
            {
                throw new PayloadTooLargeException($"body exceeds {max} bytes");
            }
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }
}
