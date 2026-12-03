using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that calls the studio through the SDK: it supplies the staff token and the
/// site id, and turns every SDK failure into a <see cref="StudioException"/> with a status and
/// a caller-safe reason. A write the SDK can't prove either way is flagged OutcomeUnknown.
/// </summary>
public class StudioGateway
{
    /// <summary>The page cap that stops a list from running unbounded.</summary>
    public const int PageSize = 100;

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
    }

    /// <summary>A read: if the studio refuses the token, a fresh one is issued and the read runs once more.</summary>
    public async Task<T> ReadAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token, ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw Translate(ex, write: false);
            }
        }
    }

    /// <summary>A write: never re-sent here; an unknown outcome is flagged for the caller to settle.</summary>
    public async Task<T> WriteAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _tokens.Invalidate(token);
            throw Translate(ex, write: true);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, write: true);
        }
    }

    /// <summary>
    /// Walks pages of a list read. Returns the items, the studio's total, and whether every
    /// page was read (false when the page cap stopped it).
    /// </summary>
    public async Task<(List<TItem> Items, int Total, bool Complete)> ReadAllAsync<TPage, TItem>(
        Func<string, int, int, CancellationToken, Task<TPage>> fetch,
        Func<TPage, (IReadOnlyList<TItem>? Items, int? Total)> extract,
        int maxPages, CancellationToken ct)
    {
        var all = new List<TItem>();
        var total = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var offset = page * PageSize;
            var response = await ReadAsync((token, c) => fetch(token, offset, PageSize, c), ct);
            var (items, reportedTotal) = extract(response);
            all.AddRange(items ?? []);
            total = reportedTotal ?? all.Count;
            if (items is null || items.Count == 0 || all.Count >= total)
                return (all, total, true);
        }
        return (all, total, false);
    }

    public StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
            {
                var status = (int)rde.StatusCode;
                // A readable-status error body that did not fit: the studio refused, only the detail is lost.
                if (status >= 400 && status < 500)
                    return new StudioException(write ? 409 : 422, "The studio refused the request.", inner: ex);
                _logger.LogError(ex, "Studio answer could not be read (HTTP {Status})", status);
                return new StudioException(502, "The studio's answer could not be understood.", outcomeUnknown: write, inner: ex);
            }
            case ApiException api:
            {
                var (code, message) = ReadError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Studio answered HTTP {Status} code {Code}", status, code);
                if (status >= 500)
                    return new StudioException(502, "The studio had an error.", outcomeUnknown: write, inner: ex);
                return status switch
                {
                    401 or 403 => new StudioException(502, "The studio refused this app's credentials or permissions.", inner: ex),
                    404 => new StudioException(404, message, inner: ex),
                    409 => new StudioException(409, message, inner: ex),
                    429 => new StudioException(503, "The studio is busy, try again shortly.", inner: ex),
                    400 => new StudioException(write && !(code?.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ?? false) ? 409 : 400,
                        message, inner: ex),
                    _ => new StudioException(422, message, inner: ex),
                };
            }
            case SdkTimeoutException:
                return new StudioException(504, "The studio did not answer in time.", outcomeUnknown: write, inner: ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio could not be reached.", outcomeUnknown: write, inner: ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are missing or could not be applied");
                return new StudioException(502, "The studio credentials are not configured.", inner: ex);
            default:
                _logger.LogError(ex, "Unexpected studio failure");
                return new StudioException(502, "The studio call failed.", outcomeUnknown: write, inner: ex);
        }
    }

    private static (string? Code, string Message) ReadError(ApiException api)
    {
        const string fallback = "The studio refused the request.";
        if (api is not ApiException<RawError> raw)
            return (null, fallback);
        try
        {
            using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return (code, string.IsNullOrWhiteSpace(message) ? fallback : message!);
            }
        }
        catch (JsonException)
        {
            // not JSON (a gateway page): fall through to the generic reason
        }
        return (null, fallback);
    }
}
