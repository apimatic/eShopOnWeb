using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: token handling, the call budget, error translation,
/// paging, cached reference data and site-time conversion.
/// </summary>
public class StudioGateway
{
    public const int PAGE_SIZE = 100;
    public const int MAX_PAGES = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RefDataTtl = TimeSpan.FromHours(1);

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;

    private readonly StudioTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, IMemoryCache cache, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    // ---------- budget + translation ----------

    /// <summary>Runs the body under the total call budget and translates every SDK failure.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time. Please try again.");
        }
        catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException && Translate(ex) is not null)
        {
            throw Translate(ex)!;
        }
    }

    /// <summary>
    /// A write whose result we cannot read: the connection failed, the budget ran out, or Mindbody answered 2xx with a
    /// body the SDK could not parse (the write happened). All three are settled by re-reading, never reported as failures.
    /// </summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException || ex is OperationCanceledException
        || (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    public StudioException? Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, ReadReason(api.Error), api);
            case ApiException<IssueTokenError> api:
                _logger.LogError("Mindbody token issue refused with {Status}", (int)api.StatusCode);
                return new StudioException(502, "The studio system rejected the app credentials.", api);
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Mindbody returned an unreadable response ({Status})", (int)rde.StatusCode);
                return new StudioException(502, "The studio system returned a response that could not be processed.", rde);
            case ApiException api:
                return FromStatus(api.StatusCode, null, api);
            case SdkTimeoutException to:
                return new StudioException(504, "The studio system did not answer in time. Please try again.", to);
            case SdkConnectionException cx:
                return new StudioException(503, "The studio system is unreachable. Please try again.", cx);
            case AuthSchemeException au:
                _logger.LogError(au, "Mindbody credentials are not usable");
                return new StudioException(502, "The studio integration is not authorised.", au);
        }
        return null;
    }

    private StudioException FromStatus(HttpStatusCode status, string? reason, Exception inner)
    {
        int code = (int)status;
        _logger.LogWarning("Mindbody answered {Status}: {Reason}", code, reason);
        reason ??= "The studio system refused the request.";
        return code switch
        {
            401 or 403 => new StudioException(502, "The studio integration is not authorised for this operation.", inner),
            429 => new StudioException(503, "The studio system is busy. Please try again.", inner),
            404 => new StudioException(404, reason, inner),
            400 => new StudioException(400, reason, inner),
            409 => new StudioException(409, reason, inner),
            >= 400 and < 500 => new StudioException(422, reason, inner),
            _ => new StudioException(502, "The studio system failed to process the request.", inner),
        };
    }

    private static string? ReadReason(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object
                && err.TryGetProperty("Message", out var msg) && msg.ValueKind == JsonValueKind.String)
                return msg.GetString();
        }
        catch
        {
            // not JSON: no reason to show
        }
        return null;
    }

    // ---------- authenticated calls ----------

    /// <summary>Calls Mindbody with the staff token; a 401 re-issues the token once and repeats the call.</summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> op, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await op(token);
        }
        catch (ApiException api) when (api.StatusCode == HttpStatusCode.Unauthorized)
        {
            _tokens.Invalidate(token);
            var fresh = await _tokens.GetAsync(ct);
            return await op(fresh);
        }
    }

    /// <summary>Reads every page. Returns the items and whether the page cap cut the list short.</summary>
    public async Task<(List<T> Items, bool Truncated)> PageAllAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        int offset = 0;
        for (int page = 0; page < MAX_PAGES; page++)
        {
            var (items, total) = await fetch(PAGE_SIZE, offset);
            if (items is null || items.Count == 0)
                return (all, false);
            all.AddRange(items);
            offset += items.Count;
            if (total.HasValue ? offset >= total.Value : items.Count < PAGE_SIZE)
                return (all, false);
        }
        return (all, true);
    }

    // ---------- site time ----------

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        var id = await _cache.GetOrCreateAsync("studio:tz:" + SiteId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = RefDataTtl;
            var resp = await CallAsync(t => Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = t,
                RequestSiteIds = int.TryParse(SiteId, out var sid) ? new[] { sid } : null,
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                // GetSites has no SiteId member on its request record; the header is still required
                Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId) },
            }, ct), ct);
            var site = resp.Sites?.FirstOrDefault(s => s.Id.ToString() == SiteId) ?? resp.Sites?.FirstOrDefault();
            var tz = site?.TimeZone;
            if (string.IsNullOrWhiteSpace(tz))
                throw new StudioException(502, "The studio time zone is not available.");
            return tz;
        });
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id!);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException)
        {
            throw new StudioException(502, "The studio time zone is not recognised.", ex);
        }
    }

    /// <summary>
    /// Mindbody sends class and slot times as site-local wall-clock strings with no offset. The SDK deserializer attaches
    /// a machine-dependent offset to such a value, so only its wall clock (.DateTime) is meaningful: re-attach the real site offset.
    /// </summary>
    public static DateTimeOffset FromSiteWallClock(DateTimeOffset parsed, TimeZoneInfo tz)
    {
        var wall = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall));
    }

    /// <summary>A site-local wall clock as the SDK sends it (the SDK always writes UTC form; Mindbody reads the wall clock).</summary>
    public static DateTimeOffset ToWire(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// A calendar day as the SDK sends it. The SDK writes UTC and Mindbody converts it into site time before keeping
    /// only the date, so midnight UTC would land on the previous site day: send noon, which stays on the same day
    /// for every site time zone.
    /// </summary>
    public static DateTimeOffset ToWireDay(DateTime day) =>
        new(DateTime.SpecifyKind(day.Date.AddHours(12), DateTimeKind.Unspecified), TimeSpan.Zero);

    public static DateTimeOffset ToWire(DateOnly day) => ToWireDay(day.ToDateTime(TimeOnly.MinValue));

    public static DateTime SiteNow(TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime;

    // ---------- reference data (cached, expiring) ----------

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        var key = "studio:sessiontypes:" + SiteId;
        if (_cache.TryGetValue(key, out IReadOnlyList<SessionType>? hit) && hit is not null)
            return hit;
        var (items, truncated) = await PageAllAsync<SessionType>(async (limit, offset) =>
        {
            var r = await CallAsync(t => Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                Authorization = t, SiteId = SiteId, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        if (truncated)
            throw new StudioException(502, "The studio session types could not be read completely.");
        _cache.Set(key, (IReadOnlyList<SessionType>)items, RefDataTtl);
        return items;
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var key = "studio:locations:" + SiteId;
        if (_cache.TryGetValue(key, out IReadOnlyList<Location>? hit) && hit is not null)
            return hit;
        var (items, truncated) = await PageAllAsync<Location>(async (limit, offset) =>
        {
            var r = await CallAsync(t => Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                Authorization = t, SiteId = SiteId, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (truncated)
            throw new StudioException(502, "The studio locations could not be read completely.");
        _cache.Set(key, (IReadOnlyList<Location>)items, RefDataTtl);
        return items;
    }
}
