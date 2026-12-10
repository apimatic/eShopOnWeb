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
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place Mindbody calls go through: attaches the staff token and converts every SDK failure
/// into a <see cref="MindbodyCallException"/> by one mapping.
/// </summary>
public class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>A read: if Mindbody rejects the staff token, a new one is obtained and the read is repeated once.</summary>
    public async Task<T> ReadAsync<T>(Func<string, Task<T>> call, CancellationToken ct, bool retryOnAuth = true)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (retryOnAuth && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
        {
            _logger.LogWarning("Mindbody rejected the staff token (HTTP {Status}); obtaining a new one", (int)ex.StatusCode);
            await _tokens.InvalidateAsync(token, ct);
            var fresh = await _tokens.GetAsync(ct);
            try
            {
                return await call(fresh);
            }
            catch (SdkException ex2)
            {
                throw Translate(ex2, write: false);
            }
        }
        catch (SdkException ex)
        {
            throw Translate(ex, write: false);
        }
    }

    /// <summary>A write: never repeated here. A failure after which Mindbody may have acted is flagged <see cref="MindbodyCallException.Unknown"/>.</summary>
    public async Task<T> WriteAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            await _tokens.InvalidateAsync(token, ct);
            throw Translate(ex, write: true);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, write: true);
        }
    }

    public MindbodyCallException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                {
                    var (code, message) = ReadError(api.Error);
                    var status = (int)api.StatusCode;
                    _logger.LogWarning("Mindbody {Method} {Path} answered {Status} {Code}: {Message}", api.Method, api.RequestUri?.AbsolutePath, status, code, message);
                    if (status is 401 or 403)
                        return new MindbodyCallException(502, "mindbody_auth", "The studio system refused the integration's credentials.", false, status, ex);
                    if (status == 429)
                        return new MindbodyCallException(503, "mindbody_busy", "The studio system is busy; try again shortly.", write, status, ex);
                    if (status == 404)
                        return new MindbodyCallException(404, "mindbody_not_found", message ?? "Not found in the studio system.", false, status, ex);
                    if (status is >= 400 and < 500)
                        return new MindbodyCallException(422, "mindbody_rejected", message ?? "The studio system rejected the request.", false, status, ex);
                    return new MindbodyCallException(502, "mindbody_unavailable", "The studio system failed to process the request.", write, status, ex);
                }
            case ResponseDeserializationException de:
                {
                    var ok = (int)de.StatusCode is >= 200 and < 300;
                    _logger.LogError("Mindbody answer could not be read (HTTP {Status}, target {Target})", (int)de.StatusCode, de.TargetType.Name);
                    // an unreadable success is an unknown outcome for a write; an unreadable error is a rejection whose detail was lost
                    return new MindbodyCallException(502, "mindbody_unreadable", "The studio system returned an answer that could not be processed.", write && ok, (int)de.StatusCode, ex);
                }
            case ApiException api2:
                return new MindbodyCallException(502, "mindbody_unavailable", "The studio system failed to process the request.", write, (int)api2.StatusCode, ex);
            case SdkTimeoutException:
                return new MindbodyCallException(504, "mindbody_timeout", "The studio system did not answer in time.", write, null, ex);
            case SdkConnectionException:
                return new MindbodyCallException(502, "mindbody_unavailable", "The studio system could not be reached.", write, null, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or could not be applied");
                return new MindbodyCallException(500, "mindbody_misconfigured", "The studio integration is misconfigured.", false, null, ex);
            default:
                _logger.LogError(ex, "Unexpected Mindbody SDK failure");
                return new MindbodyCallException(502, "mindbody_unavailable", "The studio system failed to process the request.", write, null, ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException)
        {
        }
        return (null, null);
    }

    /// <summary>Reads every page of a list; the flag is false when the page cap was hit or the total was not reported.</summary>
    public async Task<(List<T> Items, bool Complete)> ReadAllAsync<T>(
        Func<string, int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> readPage, CancellationToken ct, int limit = 100, int maxPages = 50)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var currentOffset = offset;
            var (items, p) = await ReadAsync(token => readPage(token, limit, currentOffset), ct);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            var size = p?.PageSize is > 0 ? p.PageSize.Value : count;
            offset += size > 0 ? size : count;
            if (count == 0) return (all, p?.TotalResults is null || offset >= p.TotalResults);
            if (p?.TotalResults is null) return (all, false);
            if (offset >= p.TotalResults) return (all, true);
        }
        return (all, false);
    }
}
