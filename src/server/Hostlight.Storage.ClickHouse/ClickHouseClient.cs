using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;

namespace Hostlight.Storage.ClickHouse;

/// <summary>ClickHouse failed or could not be reached. Callers translate this into 503.</summary>
public sealed class ClickHouseUnavailableException : Exception
{
    public ClickHouseUnavailableException() { }
    public ClickHouseUnavailableException(string message) : base(message) { }
    public ClickHouseUnavailableException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Minimal client for ClickHouse's HTTP interface. Queries use server-side
/// parameters (param_*), never string concatenation of values.
/// </summary>
public sealed class ClickHouseClient
{
    private readonly HttpClient _http;
    private readonly ClickHouseOptions _options;

    public ClickHouseClient(HttpClient http, IOptions<ClickHouseOptions> options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        _http = http;
        _options = options.Value;
        _http.BaseAddress = _options.Url;
        _http.Timeout = _options.Timeout;
    }

    public string Database => _options.Database;

    /// <summary>Runs a statement or query and returns the response body.</summary>
    public async Task<string> ExecuteAsync(string sql, IReadOnlyDictionary<string, string>? parameters = null,
        bool useDatabase = true, CancellationToken ct = default)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (useDatabase)
        {
            query["database"] = _options.Database;
        }
        if (parameters is not null)
        {
            foreach (var (k, v) in parameters)
            {
                query["param_" + k] = v;
            }
        }
        using var content = new StringContent(sql, Encoding.UTF8, "text/plain");
        using var resp = await SendAsync(query, content, ct).ConfigureAwait(false);
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts RowBinary data. With asyncInsert the call returns only after the
    /// server has flushed the data to disk (wait_for_async_insert=1).
    /// </summary>
    public async Task InsertRowBinaryAsync(string table, string columns, byte[] body, string? dedupToken,
        bool asyncInsert, CancellationToken ct)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["database"] = _options.Database,
            ["query"] = string.Create(CultureInfo.InvariantCulture, $"INSERT INTO {table} ({columns}) FORMAT RowBinary"),
        };
        if (asyncInsert)
        {
            query["async_insert"] = "1";
            query["wait_for_async_insert"] = "1";
            query["async_insert_deduplicate"] = "1";
        }
        if (dedupToken is not null)
        {
            query["insert_deduplication_token"] = dedupToken;
        }
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var resp = await SendAsync(query, content, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(Dictionary<string, string> query, HttpContent content, CancellationToken ct)
    {
        var qs = string.Join('&', query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        using var req = new HttpRequestMessage(HttpMethod.Post, "/?" + qs) { Content = content };
        req.Headers.Add("X-ClickHouse-User", _options.User);
        req.Headers.Add("X-ClickHouse-Key", _options.Password);
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ClickHouseUnavailableException("ClickHouse is unreachable: " + ex.Message, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ClickHouseUnavailableException("ClickHouse request timed out", ex);
        }
        if (resp.IsSuccessStatusCode)
        {
            return resp;
        }
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var status = resp.StatusCode;
        resp.Dispose();
        var message = $"ClickHouse returned {(int)status}: {Truncate(body, 500)}";
        // Server-side overload or unavailability is retryable; anything else is a bug or bad schema.
        if (status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests or HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway
            || body.Contains("TOO_MANY_PARTS", StringComparison.Ordinal) || body.Contains("MEMORY_LIMIT_EXCEEDED", StringComparison.Ordinal)
            || body.Contains("TIMEOUT_EXCEEDED", StringComparison.Ordinal))
        {
            throw new ClickHouseUnavailableException(message);
        }
        throw new InvalidOperationException(message);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s.Trim() : s[..n].Trim();
}
