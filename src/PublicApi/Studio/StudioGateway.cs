using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls Mindbody: adds the site and staff token, bounds the call, and turns every failure into
/// a <see cref="StudioException"/> with a status and a reason that is safe to show.
/// </summary>
public sealed class StudioGateway
{
    public static readonly TimeSpan HandlerBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private const int PageSize = 100;
    public const int MaxPages = 30;

    private readonly StaffTokenProvider _tokens;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioGateway> _logger;

    public MindbodyPublicApiClient Client { get; }

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IMemoryCache cache,
        ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _cache = cache;
        _logger = logger;
    }

    public string SiteId => _tokens.SiteId;

    /// <summary>A token that also stops after the whole-handler budget, so a request never outlives it.</summary>
    public static CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(HandlerBudget);
        return cts;
    }

    public Task<T> Read<T>(Func<string, RequestOptions, CancellationToken, Task<T>> op, CancellationToken ct) =>
        Execute(op, write: false, ct);

    /// <summary>A write is never resent by the SDK; a refused token (401) is re-issued once since nothing was done.</summary>
    public Task<T> Write<T>(Func<string, RequestOptions, CancellationToken, Task<T>> op, CancellationToken ct) =>
        Execute(op, write: true, ct);

    private async Task<T> Execute<T>(Func<string, RequestOptions, CancellationToken, Task<T>> op, bool write, CancellationToken ct)
    {
        var options = new RequestOptions { MaxRetries = write ? 0 : 1 };
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await op(token, options, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                var status = ex is ApiException api ? (int)api.StatusCode : (int?)null;
                var authFailure = status == 401 || (status == 403 && !write);
                if (authFailure && attempt == 0)
                {
                    _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one", status);
                    _tokens.Invalidate(token);
                    continue;
                }
                throw Translate(ex, write);
            }
        }
    }

    private StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = ReadDetail(ex);
                _logger.LogWarning("Mindbody answered {Status}: {Detail}", status, detail);
                if (status is >= 200 and < 300)
                    return new StudioException(502, "The studio system returned an unreadable answer.", write, ex);
                if (status is 401 or 403)
                    return new StudioException(502, "The studio system refused this request.", false, ex);
                if (status == 429)
                    return new StudioException(503, "The studio system is busy; try again shortly.", false, ex);
                if (status >= 500)
                    return new StudioException(502, "The studio system failed to process the request.", write, ex);
                return new StudioException(422, string.IsNullOrWhiteSpace(detail) ? $"The studio refused the request ({status})." : detail, false, ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Mindbody call timed out");
                return new StudioException(504, "The studio system did not answer in time.", write, ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Mindbody unreachable");
                return new StudioException(502, "The studio system could not be reached.", write, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody API key missing or not applied");
                return new StudioException(503, "The studio system is not configured.", false, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio system failed to process the request.", write, ex);
        }
    }

    private static string ReadDetail(Exception ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                var e = raw.Error.ReadAsJson<ApiErrorResponseModel>()?.Error;
                if (e is not null && !string.IsNullOrWhiteSpace(e.Message))
                    return string.IsNullOrWhiteSpace(e.Code) ? e.Message! : $"{e.Code}: {e.Message}";
            }
        }
        catch (Exception)
        {
            // The body is not the documented error shape; fall back to the generic reason.
        }
        return string.Empty;
    }

    /// <summary>Walk limit/offset pages until the provider's total, bounded by <paramref name="maxPages"/>.</summary>
    public async Task<(List<TItem> Items, bool Truncated, int? Total)> Page<TItem>(
        Func<int, int, Task<(IReadOnlyList<TItem>? Items, PaginationResponse? Pagination)>> fetch, int maxPages = MaxPages)
    {
        var all = new List<TItem>();
        var offset = 0;
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, pagination) = await fetch(offset, PageSize);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = pagination?.TotalResults ?? total;
            offset += count;
            if (count == 0) return (all, false, total);
            if (total is int t ? offset >= t : count < PageSize) return (all, false, total);
        }
        return (all, true, total);
    }

    // ---- Site context, cached (15 minutes) ---------------------------------------------------------------

    private async Task<T> Cached<T>(string key, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, CacheTtl);
        return value;
    }

    public Task<TimeZoneInfo> SiteTimeZone(CancellationToken ct) => Cached("studio:tz", async () =>
    {
        var res = await Read((auth, ro, c) => Client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
        {
            Authorization = auth,
            RequestSiteIds = int.TryParse(SiteId, out var id) ? new[] { id } : null,
        }, ro with { Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("siteId", SiteId) } }, c), ct);
        // GetSites' request record has no SiteId member, so the site header is passed through the request options.
        var name = res.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException(503, "The studio's time zone is not available.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(name); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("Unrecognised Mindbody site time zone '{Zone}'", name);
            throw new StudioException(503, "The studio's time zone is not recognised.", false, ex);
        }
    });

    public Task<List<SessionType>> SessionTypes(CancellationToken ct) => Cached("studio:sessiontypes", async () =>
    {
        var (items, truncated, _) = await Page<SessionType>(async (offset, limit) =>
        {
            var r = await Read((auth, ro, c) => Client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = SiteId, Authorization = auth, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
            }, ro, c), ct);
            return (r.SessionTypes, r.PaginationResponse);
        });
        if (truncated) throw new StudioException(503, "The studio's session types could not be read completely.");
        return items;
    });

    public Task<List<Location>> Locations(CancellationToken ct) => Cached("studio:locations", async () =>
    {
        var (items, truncated, _) = await Page<Location>(async (offset, limit) =>
        {
            var r = await Read((auth, ro, c) => Client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
            {
                SiteId = SiteId, Authorization = auth, RequestLimit = limit, RequestOffset = offset,
            }, ro, c), ct);
            return (r.Locations, r.PaginationResponse);
        });
        if (truncated) throw new StudioException(503, "The studio's locations could not be read completely.");
        return items;
    });

    public Task<List<string>> ReferralTypes(CancellationToken ct) => Cached("studio:referrals", async () =>
    {
        var r = await Read((auth, ro, c) => Client.ClientApi.GetClientReferralTypes(new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
        {
            SiteId = SiteId, Authorization = auth,
        }, ro, c), ct);
        return (r.ReferralTypes ?? new List<string>()).ToList();
    });

    public Task<List<string>> RequiredClientFields(CancellationToken ct) => Cached("studio:requiredfields", async () =>
    {
        var r = await Read((auth, ro, c) => Client.ClientApi.GetRequiredClientFields(new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest
        {
            SiteId = SiteId, Authorization = auth,
        }, ro, c), ct);
        return (r.RequiredClientFields ?? new List<string>()).ToList();
    });
}
