using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PDFSub;

/// <summary>
/// Official .NET SDK for the PDFSub API.
/// </summary>
/// <example>
/// <code>
/// var client = new PDFSubClient("sk_live_...");
/// var pdf = await client.Convert.PdfAsync(new
/// {
///     source = new { url = "https://example.com" },
///     format = "A4",
/// });
/// await File.WriteAllBytesAsync("out.pdf", pdf);
/// </code>
/// </example>
public sealed class PDFSubClient : IDisposable
{
    public const string Version = "0.1.0";
    private const string DefaultBaseUrl = "https://pdfsub.com/api/v1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly HttpClient _http;
    private readonly bool _ownHttp;
    private readonly int _maxRetries;
    private readonly string _userAgent;

    public ConvertResource Convert { get; }
    public TemplatesResource Templates { get; }
    public JobsResource Jobs { get; }
    public WebhookSecretsResource WebhookSecrets { get; }

    public PDFSubClient(
        string apiKey,
        string? baseUrl = null,
        HttpClient? httpClient = null,
        int maxRetries = 3,
        string? userAgent = null)
    {
        if (string.IsNullOrEmpty(apiKey)) throw new PDFSubException("apiKey is required");
        _apiKey = apiKey;
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            _ownHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownHttp = false;
        }
        _maxRetries = maxRetries;
        _userAgent = userAgent ?? $"pdfsub-dotnet-sdk/{Version}";

        Convert = new ConvertResource(this);
        Templates = new TemplatesResource(this);
        Jobs = new JobsResource(this);
        WebhookSecrets = new WebhookSecretsResource(this);
    }

    public void Dispose()
    {
        if (_ownHttp) _http.Dispose();
    }

    /// <summary>
    /// Constant-time verify a <c>X-PDFSub-Signature</c> header value against
    /// the HMAC-SHA256 of body computed with secret.
    /// </summary>
    public static bool VerifyWebhook(byte[] body, string signature, string secret)
    {
        var presented = signature.StartsWith("sha256=") ? signature[7..] : signature;
        using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var computedBytes = mac.ComputeHash(body);
        var computed = Convert2Hex(computedBytes);
        if (presented.Length != computed.Length) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(presented),
            Encoding.ASCII.GetBytes(computed)
        );
    }

    private static string Convert2Hex(byte[] data)
    {
        var sb = new StringBuilder(data.Length * 2);
        foreach (var b in data) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    // -----------------------------------------------------------------------
    // Internal HTTP plumbing
    // -----------------------------------------------------------------------

    internal async Task<(byte[] Body, string? RequestId)> RequestAsync(
        HttpMethod method,
        string path,
        object? body,
        bool binary,
        CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            attempt++;
            using var req = new HttpRequestMessage(method, _baseUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            req.Headers.UserAgent.ParseAdd(_userAgent);
            req.Headers.Accept.ParseAdd(binary ? "*/*" : "application/json");
            if (method == HttpMethod.Post)
            {
                req.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
            }
            if (body is not null)
            {
                req.Content = JsonContent.Create(body, options: JsonOptions);
            }

            HttpResponseMessage? response = null;
            try
            {
                response = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt <= _maxRetries)
            {
                await Task.Delay(BackoffMs(attempt, null), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException exc)
            {
                throw new PDFSubException($"request failed after {attempt} attempts: {exc.Message}", exc);
            }

            using (response)
            {
                var requestId = response.Headers.TryGetValues("x-request-id", out var ridValues)
                    ? string.Join(",", ridValues)
                    : null;

                if (response.IsSuccessStatusCode)
                {
                    var raw = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    return (raw, requestId);
                }

                var statusCode = (int)response.StatusCode;
                var isTransient = statusCode >= 500 || statusCode == 429;
                if (isTransient && attempt <= _maxRetries)
                {
                    int? retryAfter = response.Headers.RetryAfter?.Delta?.TotalSeconds is double s
                        ? (int)s
                        : null;
                    await Task.Delay(BackoffMs(attempt, retryAfter), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var bodyBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                JsonElement? parsed = null;
                try
                {
                    if (bodyBytes.Length > 0)
                        parsed = JsonDocument.Parse(bodyBytes).RootElement;
                }
                catch { /* fall through */ }

                var code = TryReadString(parsed, "error", "code") ?? $"http_{statusCode}";
                var message = TryReadString(parsed, "error", "message")
                              ?? $"PDFSub API returned {statusCode}";
                int? retryAfterSeconds = response.Headers.RetryAfter?.Delta?.TotalSeconds is double rs
                    ? (int)rs
                    : null;

                throw new PDFSubHttpException(message, statusCode, code, requestId, retryAfterSeconds, parsed);
            }
        }
    }

    private static int BackoffMs(int attempt, int? retryAfterSeconds)
    {
        if (retryAfterSeconds is int s && s > 0) return Math.Min(s * 1000, 30_000);
        var basems = Math.Min(250 * (int)Math.Pow(2, attempt - 1), 30_000);
        var jitter = (int)(basems * (Random.Shared.NextDouble() * 0.5 - 0.25));
        return Math.Max(0, basems + jitter);
    }

    private static string? TryReadString(JsonElement? root, params string[] path)
    {
        if (root is null) return null;
        var node = root.Value;
        foreach (var p in path)
        {
            if (node.ValueKind != JsonValueKind.Object) return null;
            if (!node.TryGetProperty(p, out var next)) return null;
            node = next;
        }
        return node.ValueKind == JsonValueKind.String ? node.GetString() : null;
    }

    internal JsonElement ParseJson(byte[] data) => JsonDocument.Parse(data).RootElement;
}

public sealed class ConvertResource
{
    private readonly PDFSubClient _c;
    internal ConvertResource(PDFSubClient c) => _c = c;

    public async Task<byte[]> PdfAsync(object parameters, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Post, "/convert/pdf", parameters, true, cancellationToken).ConfigureAwait(false);
        return body;
    }

    public async Task<byte[]> ImageAsync(object parameters, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Post, "/convert/image", parameters, true, cancellationToken).ConfigureAwait(false);
        return body;
    }

    public async Task<string> TextAsync(object parameters, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Post, "/convert/text", parameters, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body).GetProperty("text").GetString() ?? "";
    }

    public async Task<string> MarkdownAsync(object parameters, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Post, "/convert/markdown", parameters, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body).GetProperty("markdown").GetString() ?? "";
    }
}

public sealed class TemplatesResource
{
    private readonly PDFSubClient _c;
    internal TemplatesResource(PDFSubClient c) => _c = c;

    public async Task<JsonElement> ListAsync(CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Get, "/templates", null, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body).GetProperty("templates");
    }

    public async Task<JsonElement> CreateAsync(object parameters, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Post, "/templates", parameters, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body);
    }

    public async Task<JsonElement> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Get, $"/templates/{Uri.EscapeDataString(id)}", null, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body);
    }

    public async Task<JsonElement> UpdateAsync(string id, object parameters, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Put, $"/templates/{Uri.EscapeDataString(id)}", parameters, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
        => _c.RequestAsync(HttpMethod.Delete, $"/templates/{Uri.EscapeDataString(id)}", null, false, cancellationToken);
}

public sealed class JobsResource
{
    private readonly PDFSubClient _c;
    internal JobsResource(PDFSubClient c) => _c = c;

    public async Task<JsonElement> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Get, $"/jobs/{Uri.EscapeDataString(id)}", null, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body);
    }

    public async Task<JsonElement> WaitAsync(
        string id,
        TimeSpan? interval = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var pollInterval = interval ?? TimeSpan.FromSeconds(2);
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(10));
        while (true)
        {
            var job = await GetAsync(id, cancellationToken).ConfigureAwait(false);
            var status = job.TryGetProperty("status", out var s) ? s.GetString() : null;
            if (status is "succeeded" or "failed") return job;
            if (DateTime.UtcNow > deadline)
                throw new PDFSubException($"job {id} did not finish before timeout");
            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }
}

public sealed class WebhookSecretsResource
{
    private readonly PDFSubClient _c;
    internal WebhookSecretsResource(PDFSubClient c) => _c = c;

    public async Task<JsonElement> ListAsync(CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Get, "/webhooks/secrets", null, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body).GetProperty("secrets");
    }

    public async Task<JsonElement> CreateAsync(object parameters, CancellationToken cancellationToken = default)
    {
        var (body, _) = await _c.RequestAsync(HttpMethod.Post, "/webhooks/secrets", parameters, false, cancellationToken).ConfigureAwait(false);
        return _c.ParseJson(body);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
        => _c.RequestAsync(HttpMethod.Delete, $"/webhooks/secrets/{Uri.EscapeDataString(id)}", null, false, cancellationToken);
}

// ---------------------------------------------------------------------------
// Exceptions
// ---------------------------------------------------------------------------

public class PDFSubException : Exception
{
    public PDFSubException(string message) : base(message) { }
    public PDFSubException(string message, Exception inner) : base(message, inner) { }
}

public sealed class PDFSubHttpException : PDFSubException
{
    public int Status { get; }
    public string Code { get; }
    public string? RequestId { get; }
    public int? RetryAfterSeconds { get; }
    public JsonElement? Body { get; }

    public PDFSubHttpException(string message, int status, string code, string? requestId, int? retryAfterSeconds, JsonElement? body)
        : base(message)
    {
        Status = status;
        Code = code;
        RequestId = requestId;
        RetryAfterSeconds = retryAfterSeconds;
        Body = body;
    }
}
