using System;
using System.Collections.Concurrent;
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
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using ClientReq = MindbodyPublicApi.Requests.ClientApi;
using SiteReq = MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public readonly record struct StudioAuth(string SiteId, string Token);

/// <summary>
/// The one place that talks to the Mindbody SDK: staff token, 401 re-issue, error translation, paging and cached lookups.
/// </summary>
public sealed class StudioGateway
{
    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioGateway> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public const int PageSize = 100;
    private const int MaxPages = 500;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodySettings> settings,
        IMemoryCache cache, ILogger<StudioGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;

    // ---------------------------------------------------------------- calls

    /// <summary>
    /// Runs one Mindbody operation with the staff token. A write whose connection fails or whose answer cannot be read
    /// throws <see cref="StudioUnknownOutcomeException"/> (it may have landed); a refusal throws <see cref="StudioException"/>.
    /// </summary>
    public async Task<T> Call<T>(Func<StudioAuth, Task<T>> operation, CancellationToken ct, bool write = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            var auth = new StudioAuth(_settings.CurrentValue.SiteId!, token);
            try
            {
                return await operation(auth);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && attempt == 0
                                                    && !IsPermissionRefusal(ex))
            {
                _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one.", (int)ex.StatusCode);
                await _tokens.InvalidateAsync(token, ct);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex, write);
            }
            catch (ResponseDeserializationException ex)
            {
                var status = (int)ex.StatusCode;
                if (status is >= 200 and < 300 && write)
                    throw new StudioUnknownOutcomeException("The studio's answer could not be read.", ex);
                throw StudioException.Unavailable("The studio answered with something unreadable.", "studio_unreadable", ex);
            }
            catch (SdkConnectionException ex) // includes SdkTimeoutException
            {
                if (write) throw new StudioUnknownOutcomeException("The studio did not answer.", ex);
                throw StudioException.Unavailable("The studio did not answer in time.", "studio_timeout", ex);
            }
            catch (AuthSchemeException ex)
            {
                throw StudioException.Unavailable("The studio is not available right now.", "studio_auth", ex);
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                if (write) throw new StudioUnknownOutcomeException("The request ran out of time.", ex);
                throw;
            }
        }
    }

    private static bool IsPermissionRefusal(ApiException<RawError> ex)
    {
        var (code, _) = ReadError(ex.Error);
        return code is not null && code.Contains("Permission", StringComparison.OrdinalIgnoreCase);
    }

    private StudioException Translate(ApiException<RawError> ex, bool write)
    {
        var (code, message) = ReadError(ex.Error);
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Mindbody refused a call: status {Status}, code {Code}", status, code);
        if (status is 401 or 403 or 429 || status >= 500)
        {
            if (write && status >= 500) return new StudioUnknownOutcomeException("The studio failed while handling the request.", ex);
            return StudioException.Unavailable("The studio is not available right now.", "studio_unavailable", ex);
        }
        if (status == 404) return StudioException.NotFound(message ?? "The studio does not know that.", code ?? "not_found");
        return StudioException.Refused(message ?? "The studio refused the request.", code ?? "refused");
    }

    public static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e)
                && e.ValueKind == JsonValueKind.Object)
            {
                string? Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return (Str("Code"), Str("Message"));
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    // ---------------------------------------------------------------- paging

    /// <summary>Walks Limit/Offset pages; <c>Truncated</c> is true when the walk stopped before the end was proven.</summary>
    public static async Task<(List<T> Items, bool Truncated)> Walk<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> page)
    {
        var all = new List<T>();
        var offset = 0;
        for (var i = 0; i < MaxPages; i++)
        {
            var (items, total) = await page(offset);
            var n = items?.Count ?? 0;
            if (n > 0) all.AddRange(items!);
            offset += n;
            if (n == 0) return (all, false);
            if (total.HasValue ? offset >= total.Value : n < PageSize) return (all, false);
        }
        return (all, true);
    }

    // ---------------------------------------------------------------- cached lookups

    private async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue(key, out hit) && hit is not null) return hit;
            var value = await load();            // failures propagate and are never cached
            _cache.Set(key, value, ttl);
            return value;
        }
        finally { gate.Release(); }
    }

    public Task<TimeZoneInfo> GetSiteZone(CancellationToken ct) => Cached("studio:zone", TimeSpan.FromHours(6), async () =>
    {
        var site = await Call(a => _client.SiteApi.GetSites(new SiteReq.GetSitesOperationRequest
        {
            Authorization = a.Token,
            RequestSiteIds = [_settings.CurrentValue.SiteIdNumber],
            // GetSites has no SiteId on its request record; without the header Mindbody denies access
        }, requestOptions: new RequestOptions { Headers = [new HeaderParam("siteId", a.SiteId)] }, cancellationToken: ct), ct);
        var id = site.Sites?.FirstOrDefault(s => s.Id == _settings.CurrentValue.SiteIdNumber)?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw StudioException.Unavailable("The studio time zone is not known.", "studio_timezone");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
                return TimeZoneInfo.FindSystemTimeZoneById(win);
            throw StudioException.Unavailable("The studio time zone is not supported.", "studio_timezone", ex);
        }
    });

    public Task<List<Location>> GetLocations(CancellationToken ct) => Cached("studio:locations", TimeSpan.FromMinutes(30), async () =>
    {
        var (items, truncated) = await Walk<Location>(async off =>
        {
            var r = await Call(a => _client.SiteApi.GetLocations(new SiteReq.GetLocationsOperationRequest
            {
                SiteId = a.SiteId, Authorization = a.Token, RequestLimit = PageSize, RequestOffset = off,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw StudioException.Unavailable("The studio locations could not be read completely.", "studio_incomplete");
        return items;
    });

    public Task<List<SessionType>> GetSessionTypes(CancellationToken ct) => Cached("studio:sessiontypes", TimeSpan.FromMinutes(30), async () =>
    {
        var (items, truncated) = await Walk<SessionType>(async off =>
        {
            var r = await Call(a => _client.SiteApi.GetSessionTypes(new SiteReq.GetSessionTypesOperationRequest
            {
                SiteId = a.SiteId, Authorization = a.Token, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = off,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw StudioException.Unavailable("The studio session types could not be read completely.", "studio_incomplete");
        return items;
    });

    public Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct) => Cached("studio:referrals", TimeSpan.FromHours(1), async () =>
    {
        var r = await Call(a => _client.ClientApi.GetClientReferralTypes(new ClientReq.GetClientReferralTypesOperationRequest
        {
            SiteId = a.SiteId, Authorization = a.Token,
        }, cancellationToken: ct), ct);
        return r.ReferralTypes ?? (IReadOnlyList<string>)Array.Empty<string>();
    });

    public Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct) => Cached("studio:required", TimeSpan.FromHours(1), async () =>
    {
        var r = await Call(a => _client.ClientApi.GetRequiredClientFields(new ClientReq.GetRequiredClientFieldsRequest
        {
            SiteId = a.SiteId, Authorization = a.Token,
        }, cancellationToken: ct), ct);
        return r.RequiredClientFields ?? (IReadOnlyList<string>)Array.Empty<string>();
    });

    // ---------------------------------------------------------------- time

    /// <summary>Converts an instant to the site's wall clock, carrying the site's UTC offset at that instant.</summary>
    public async Task<DateTimeOffset> ToSite(DateTimeOffset instant, CancellationToken ct)
    {
        var zone = await GetSiteZone(ct);
        return TimeZoneInfo.ConvertTime(instant, zone);
    }

    /// <summary>
    /// Mindbody sends class and availability times as site wall-clock time without an offset, which the SDK reads as UTC.
    /// A value that arrived with a real (non-zero) offset is kept; a zero-offset value is the site wall clock.
    /// </summary>
    public async Task<DateTimeOffset> FromWire(DateTimeOffset wire, CancellationToken ct)
    {
        if (wire.Offset != TimeSpan.Zero) return wire;
        var zone = await GetSiteZone(ct);
        return LocalToInstant(wire.DateTime, zone);
    }

    public static DateTimeOffset LocalToInstant(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);        // DST gap: first valid time after it
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Mindbody compares these by calendar date only: noon UTC on the day keeps the date whatever the zone.</summary>
    public static DateTimeOffset DateParam(DateOnly day) => new(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);
}
