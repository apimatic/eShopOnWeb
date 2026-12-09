using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The single door to Mindbody. Every SDK call of a request goes through here, so that:
/// the staff token and SiteId are applied in one place, one deadline bounds the whole request
/// (the per-attempt SDK timeout alone would add up across the several calls of a booking),
/// and every failure leaves as a <see cref="StudioException"/> with a status and a caller-safe reason.
/// </summary>
public class StudioGateway : IDisposable
{
    /// <summary>Budget for everything one request does against Mindbody.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StudioGateway> _logger;
    private readonly CancellationTokenSource _deadline;

    public StudioGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens,
        IOptionsMonitor<MindbodyOptions> options, IHttpContextAccessor http, ILogger<StudioGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _logger = logger;
        _deadline = CancellationTokenSource.CreateLinkedTokenSource(http.HttpContext?.RequestAborted ?? CancellationToken.None);
        _deadline.CancelAfter(RequestBudget);
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _options.CurrentValue.SiteId!;

    /// <summary>The deadline of this request; pass it to anything long-running.</summary>
    public CancellationToken Deadline => _deadline.Token;

    /// <summary>True when the request budget is spent (a paging loop must stop and say it is partial).</summary>
    public bool OutOfTime => _deadline.IsCancellationRequested;

    /// <summary>Runs one SDK call with the staff token. A refused token is replaced once.</summary>
    public async Task<T> CallAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call, bool write = false)
    {
        var ct = _deadline.Token;
        string token = await _tokens.GetAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(token, ct);
            }
            catch (ApiException ex) when (attempt == 0 && IsTokenRefusal(ex))
            {
                _logger.LogWarning("studio.{Operation}: token refused (HTTP {Status}); issuing a new one", operation, (int)ex.StatusCode);
                token = await _tokens.GetAsync(ct, rejectedToken: token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(operation, ex, write);
            }
        }
    }

    /// <summary>Runs one SDK call that must not carry the staff token (GetSites).</summary>
    public async Task<T> CallAnonymousAsync<T>(string operation, Func<CancellationToken, Task<T>> call)
    {
        try
        {
            return await call(_deadline.Token);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(operation, ex, write: false);
        }
    }

    private static bool IsTokenRefusal(ApiException ex) =>
        ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private StudioException Translate(string operation, Exception ex, bool write)
    {
        switch (ex)
        {
            case OperationCanceledException when _deadline.IsCancellationRequested:
                _logger.LogWarning("studio.{Operation}: request budget spent", operation);
                return new StudioException(503, "The studio system did not answer in time.", outcomeUnknown: write, inner: ex);

            case ApiException<RawError> api:
            {
                var (code, message) = ReadError(api.Error);
                _logger.LogWarning("studio.{Operation}: Mindbody answered HTTP {Status} {Code}", operation, (int)api.StatusCode, code);
                return FromStatus(api.StatusCode, code, message, api);
            }

            case ResponseDeserializationException bad:
                _logger.LogError(bad, "studio.{Operation}: unreadable answer (HTTP {Status})", operation, (int)bad.StatusCode);
                if ((int)bad.StatusCode is >= 200 and < 300)
                    return new StudioException(503, "The studio system answered in a form we could not read.", outcomeUnknown: write, inner: bad, answeredSuccess: true);
                return FromStatus(bad.StatusCode, null, null, bad);

            case ApiException other:
                return FromStatus(other.StatusCode, null, null, other);

            case SdkException sdk: // timeouts, connection failures, credentials
                _logger.LogWarning(sdk, "studio.{Operation}: no usable answer", operation);
                return new StudioException(503, "The studio system could not be reached.", outcomeUnknown: write, inner: sdk);

            default:
                _logger.LogError(ex, "studio.{Operation}: unexpected failure", operation);
                return new StudioException(500, "Unexpected error while talking to the studio system.", inner: ex);
        }
    }

    private static StudioException FromStatus(HttpStatusCode status, string? code, string? message, Exception inner)
    {
        var s = (int)status;
        var detail = string.IsNullOrWhiteSpace(code) ? message : code + (string.IsNullOrWhiteSpace(message) ? "" : ": " + message);
        if (s == 404) return new StudioException(404, "The studio system does not know that." + Suffix(detail), code, inner: inner);
        if (s is 401 or 403 or 429 or >= 500)
            return new StudioException(503, "The studio system is temporarily unavailable.", code, inner: inner);
        // any other 4xx is Mindbody refusing what we asked: tell the caller why
        return new StudioException(409, "The studio refused the request." + Suffix(detail), code, inner: inner);
    }

    private static string Suffix(string? detail) => string.IsNullOrWhiteSpace(detail) ? "" : " (" + detail + ")";

    /// <summary>Reads <c>{"Error":{"Message":..,"Code":..}}</c> from a Mindbody error body without ever throwing.</summary>
    public static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                string? msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    /// <summary>Walks a Limit/Offset list. Stops at a page cap, the request budget or when nothing new arrives.</summary>
    public async Task<(List<TItem> Items, bool Truncated, int? Total)> PageAsync<TPage, TItem>(
        string operation,
        Func<string, int, int, CancellationToken, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<TItem>?> items,
        Func<TPage, MindbodyPublicApi.Models.PaginationResponse?> paging,
        int pageSize = 100, int maxPages = 50)
    {
        var all = new List<TItem>();
        int offset = 0, pages = 0;
        int? total = null;
        while (true)
        {
            if (pages >= maxPages || OutOfTime) return (all, true, total);
            var page = await CallAsync(operation, (auth, ct) => fetch(auth, pageSize, offset, ct));
            pages++;
            var got = items(page) ?? Array.Empty<TItem>();
            all.AddRange(got);
            var p = paging(page);
            total = p?.TotalResults ?? total;
            if (got.Count == 0) return (all, false, total);
            offset += got.Count;
            if (total is int t && offset >= t) return (all, false, total);
            if (total is null && got.Count < pageSize) return (all, false, total);
        }
    }

    public void Dispose() => _deadline.Dispose();
}
