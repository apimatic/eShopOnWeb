using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using R = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record PagedResult<T>(IReadOnlyList<T> Items, bool Partial, int? NextOffset, int? Total);

/// <summary>
/// Every call to Mindbody goes through here: staff-token handling, the site clock, reference data and the
/// by-hand page walks. Writes never let the SDK resend them (the application owns resending).
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 20;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId!;

    // ---------------------------------------------------------------- staff token

    private async Task<string> GetTokenAsync(CancellationToken ct, bool forceRefresh = false)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _token != null && _tokenExpires - _time.GetUtcNow() > TimeSpan.FromMinutes(10))
                return _token;

            var s = _settings.CurrentValue;   // re-read on every issue: a rotated staff password needs no restart
            try
            {
                var response = await _client.UserToken.IssueToken(new R.UserToken.IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, WriteOptions, ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw new StudioException(503, "The studio system did not issue a staff token.");

                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Issued a new studio staff token, valid until {Expires}", _tokenExpires);
                return _token;
            }
            catch (Exception ex) when (ex is ApiException or ResponseDeserializationException)
            {
                _logger.LogError(ex, "Studio staff login failed");
                throw new StudioException(503, "The studio staff login failed.", ex);
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                throw StudioErrors.Translate(ex);
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>Runs a staff-token call; on a 401/403 re-issues the token once and repeats the call.</summary>
    public async Task<T> StaffAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await call(token);
        }
        catch (Exception ex) when (StudioErrors.IsAuthRejection(ex))
        {
            _logger.LogWarning("Studio staff token was rejected; issuing a new one");
            token = await GetTokenAsync(ct, forceRefresh: true);
            return await call(token);
        }
    }

    // ---------------------------------------------------------------- site clock

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:zone", out TimeZoneInfo? zone) && zone != null) return zone;

        var response = await Read(() => StaffAsync(token => _client.SiteApi.GetSites(new R.SiteApi.GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = new[] { int.Parse(SiteId) },
        }, new RequestOptions { Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("siteId", SiteId) } }, ct), ct));   // GetSites has no SiteId member; the token is only valid for the site it was issued for
        var name = response.Sites?.FirstOrDefault()?.TimeZone;
        zone = Resolve(name) ?? throw new StudioException(503, "The studio's time zone could not be determined.");
        _cache.Set("studio:zone", zone, TimeSpan.FromHours(24));
        return zone;
    }

    private static TimeZoneInfo? Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(name); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var win))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(win!); } catch (Exception) { }
            }
            return null;
        }
    }

    // ---------------------------------------------------------------- reference data

    private async Task<T> Cached<T>(string key, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out T? hit) && hit != null) return hit;
        var value = await load();
        _cache.Set(key, value, ReferenceTtl);
        return value;
    }

    /// <summary>Reference data is a legal set only when complete: a capped walk fails closed.</summary>
    private static IReadOnlyList<T> Complete<T>(PagedResult<T> page) =>
        page.Partial ? throw new StudioException(503, "Studio reference data is incomplete; try again later.") : page.Items;

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        Cached("studio:locations", async () => Complete(await WalkAsync<Location>(async (off, c) =>
        {
            var r = await StaffAsync(token => _client.SiteApi.GetLocations(new R.SiteApi.GetLocationsOperationRequest
            { SiteId = SiteId, Authorization = token, RequestLimit = PageSize, RequestOffset = off }, cancellationToken: c), c);
            return (r.Locations, r.PaginationResponse);
        }, ct)));

    /// <summary>The studio's one-to-one (appointment) session types: the legal set for a session type id.</summary>
    public Task<IReadOnlyList<SessionType>> GetBookableSessionTypesAsync(CancellationToken ct) =>
        Cached("studio:sessiontypes", async () =>
        {
            var all = Complete(await WalkAsync<SessionType>(async (off, c) =>
            {
                var r = await StaffAsync(token => _client.SiteApi.GetSessionTypes(new R.SiteApi.GetSessionTypesOperationRequest
                { SiteId = SiteId, Authorization = token, RequestLimit = PageSize, RequestOffset = off }, cancellationToken: c), c);
                return (r.SessionTypes, r.PaginationResponse);
            }, ct));
            return (IReadOnlyList<SessionType>)all.Where(t => t.Id != null && string.Equals(t.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase)).ToList();
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        Cached("studio:referrals", async () =>
        {
            var r = await Read(() => StaffAsync(token => _client.ClientApi.GetClientReferralTypes(new R.ClientApi.GetClientReferralTypesOperationRequest
            { SiteId = SiteId, Authorization = token }, cancellationToken: ct), ct));
            return (IReadOnlyList<string>)(r.ReferralTypes ?? new List<string>());
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        Cached("studio:requiredfields", async () =>
        {
            var r = await Read(() => StaffAsync(token => _client.ClientApi.GetRequiredClientFields(
                new R.ClientApi.GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = token }, cancellationToken: ct), ct));
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? new List<string>());
        });

    // ---------------------------------------------------------------- paging

    /// <summary>Walks pages by hand. Stops at the page cap and then says so: the result is flagged partial.</summary>
    public async Task<PagedResult<T>> WalkAsync<T>(
        Func<int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch,
        CancellationToken ct, int maxPages = MaxPages)
    {
        var items = new List<T>();
        var offset = 0;
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var (batch, pagination) = await Read(() => fetch(offset, ct));
            var got = batch?.Count ?? 0;
            if (batch != null) items.AddRange(batch);
            total = pagination?.TotalResults ?? total;
            offset += got;
            var done = got == 0 || (total.HasValue && offset >= total.Value) || (!total.HasValue && got < PageSize);
            if (done) return new PagedResult<T>(items, false, null, total ?? items.Count);
        }
        return new PagedResult<T>(items, true, offset, total);
    }

    /// <summary>Wraps a read so SDK failures become StudioExceptions.</summary>
    public async Task<T> Read<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw StudioErrors.Translate(ex);
        }
    }
}
