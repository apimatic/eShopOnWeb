using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place every Mindbody call goes through: supplies the staff token, re-issues it once when the
/// server refuses it, and turns every SDK failure into a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private readonly MindbodyStaffTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodyStaffTokenProvider tokens, MindbodySettings settings,
        IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId!;

    /// <summary>Runs one Mindbody operation with the staff token. <paramref name="isWrite"/> marks calls whose outcome is unknown after a dropped connection.</summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> operation, CancellationToken ct, bool isWrite = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            string token;
            try
            {
                token = await _tokens.GetAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Translate(ex, false);
            }

            try
            {
                return await operation(token);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _logger.LogWarning("Mindbody rejected the staff token; issuing a new one");
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex, isWrite);
            }
        }
    }

    /// <summary>Reads every page of a list (bounded); <c>Truncated</c> says the page cap stopped the walk.</summary>
    public async Task<(List<T> Items, bool Truncated)> ReadAllAsync<T>(
        Func<string, int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        for (var i = 0; i < MaxPages; i++)
        {
            var offset = i * PageSize;
            var (items, total) = await CallAsync(token => page(token, offset, PageSize), ct);
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            if (count == 0 || (total.HasValue && all.Count >= total.Value) || (!total.HasValue && count < PageSize))
                return (all, false);
        }
        return (all, true);
    }

    /// <summary>The studio's time zone, refreshed hourly (the app runs for weeks).</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mindbody-site-zone", out TimeZoneInfo? zone) && zone != null) return zone;

        var siteId = int.Parse(_settings.SiteId!, CultureInfo.InvariantCulture);
        var response = await CallAsync(token => Client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = [siteId],
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // GetSites has no SiteId member on its request record, yet the staff token is tied to our site.
            Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _settings.SiteId)],
        }, cancellationToken: ct), ct);

        var id = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(502, "The studio did not report its time zone.");
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "Unknown studio time zone {TimeZone}", id);
            throw new StudioException(502, "The studio's time zone is not recognised.", ex);
        }
        _cache.Set("mindbody-site-zone", zone, TimeSpan.FromHours(1));
        return zone;
    }

    /// <summary>Mindbody's own message and code from an error body, when it has the usual shape.</summary>
    private static string Reason(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsBytes());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                if (!string.IsNullOrWhiteSpace(message)) return code is null ? message! : $"{message} ({code})";
            }
        }
        catch (JsonException)
        {
        }
        return "the studio system refused the request";
    }

    private StudioException Translate(Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, Reason(api.Error), api);
            case ApiException<IssueTokenError> api:
                _logger.LogError("Mindbody refused the staff credentials ({Status})", (int)api.StatusCode);
                return new StudioException(503, "The studio system is unavailable.", api);
            case ResponseDeserializationException de:
                _logger.LogError(de, "Unreadable Mindbody response ({Status})", (int)de.StatusCode);
                var unreadable = (int)de.StatusCode is >= 200 and < 300;
                return isWrite && unreadable
                    ? new StudioOutcomeUnknownException("The studio system's answer could not be read.", de)
                    : FromStatus(de.StatusCode, "the studio system answered with something unreadable", de);
            case ApiException api:
                return FromStatus(api.StatusCode, "the studio system refused the request", api);
            case SdkTimeoutException or SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody call failed without an answer");
                return isWrite
                    ? new StudioOutcomeUnknownException("The studio system did not answer in time.", ex)
                    : new StudioException(504, "The studio system did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are not usable");
                return new StudioException(503, "The studio system is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio system could not be reached.", ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, string reason, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Mindbody answered {Status}: {Reason}", code, reason);
        // Our credentials / our quota are not the caller's doing.
        if (code is 401 or 403) return new StudioException(502, "The studio system is unavailable.", inner);
        if (code == 429) return new StudioException(503, "The studio system is busy; try again shortly.", inner);
        if (code is >= 400 and < 500) return new StudioException(code == 404 ? 404 : 422, reason, inner);
        return new StudioException(502, "The studio system had a problem.", inner);
    }
}
