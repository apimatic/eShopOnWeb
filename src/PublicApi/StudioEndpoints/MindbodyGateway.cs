using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;
using ClientRequests = MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Site-wide facts and offered sets; cached with a TTL because the app runs for weeks.</summary>
public record SiteFacts(
    TimeZoneInfo Zone,
    IReadOnlyDictionary<int, Location> Locations,
    IReadOnlyDictionary<int, SessionType> SessionTypes,
    IReadOnlySet<string> ReferralTypes,
    DateTimeOffset LoadedAt);

/// <summary>
/// One place that talks to Mindbody: staff token life cycle, error translation, paging, cached site facts.
/// Singleton.
/// </summary>
public class MindbodyGateway
{
    public const int MAX_PAGES = 50;
    private static readonly TimeSpan TokenSafety = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FactsTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _factsLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private SiteFacts? _facts;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId!;
    public int SiteIdNumber => _settings.SiteIdNumber;

    // ---- staff token ------------------------------------------------------------------------

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var current = _token;
        if (current != null && DateTimeOffset.UtcNow < _tokenExpires - TokenSafety) return current;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token != null && DateTimeOffset.UtcNow < _tokenExpires - TokenSafety) return _token;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "The studio login could not be established.");
                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
                _logger.LogInformation("Mindbody staff token issued, expires {Expires}", _tokenExpires);
                return _token;
            }
            catch (ApiException<IssueTokenError> ex)
            {
                _logger.LogError("Mindbody IssueToken refused with HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(502, "The studio login was refused; contact the studio administrator.", ex);
            }
            catch (Exception ex) when (ex is ApiException or SdkConnectionException)
            {
                _logger.LogError(ex, "Mindbody IssueToken failed");
                throw new StudioException(503, "The studio system is not reachable right now.", ex);
            }
        }
        finally { _tokenLock.Release(); }
    }

    private void Invalidate(string stale)
    {
        if (_token == stale) { _token = null; _logger.LogWarning("Mindbody staff token rejected; it will be re-issued"); }
    }

    // ---- calls --------------------------------------------------------------------------------

    /// <summary>A read: every failure becomes a StudioException.</summary>
    public async Task<T> Read<T>(string name, Func<string, Task<T>> call, CancellationToken ct)
    {
        try { return await WithToken(name, call, ct); }
        catch (StudioException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw Translate(name, ex); }
    }

    /// <summary>A write: a definite provider refusal is a StudioException; "may have happened" is UnknownOutcomeException.</summary>
    public async Task<T> Write<T>(string name, Func<string, Task<T>> call, CancellationToken ct)
    {
        try { return await WithToken(name, call, ct); }
        catch (StudioException) { throw; }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError("Mindbody {Operation}: unreadable 2xx body", name);
            throw new UnknownOutcomeException(ex);
        }
        catch (ApiException ex) { throw Translate(name, ex); }
        catch (SdkConnectionException ex) { throw new UnknownOutcomeException(ex); }
        catch (OperationCanceledException ex) { throw new UnknownOutcomeException(ex); }
        catch (AuthSchemeException ex) { throw Translate(name, ex); }
    }

    private async Task<T> WithToken<T>(string name, Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                var result = await call(token);
                _logger.LogInformation("Mindbody {Operation} ok", name);
                return result;
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Rejected before it acted: safe to repeat once with a fresh token.
                Invalidate(token);
            }
        }
    }

    private static ApiErrorModel? ReadError(ApiException<RawError> ex)
    {
        try { return ex.Error.ReadAsJson<ApiErrorResponseModel>()?.Error; }
        catch (Exception) { return null; }
    }

    public StudioException Translate(string name, Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                var error = ReadError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody {Operation} refused: HTTP {Status} Code={Code} Reason={Reason}", name, status, error?.Code, error?.ReasonCode);
                var message = string.IsNullOrWhiteSpace(error?.Message) ? "The studio refused the request." : error!.Message!;
                if (status is 401 or 403) return new StudioException(502, "The studio system rejected the app's login; contact the studio administrator.", ex);
                if (status == 429) return new StudioException(503, "The studio system is busy; try again shortly.", ex);
                if (status is >= 400 and < 500) return new StudioException(status, message, ex);
                return new StudioException(503, "The studio system is unavailable right now.", ex);
            case ResponseDeserializationException de:
                _logger.LogError("Mindbody {Operation}: unreadable response (HTTP {Status})", name, (int)de.StatusCode);
                return new StudioException((int)de.StatusCode is >= 400 and < 500 ? (int)de.StatusCode : 503, "The studio system answered in an unexpected way.", ex);
            case SdkTimeoutException:
                return new StudioException(503, "The studio system did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio system is not reachable right now.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials missing or rejected");
                return new StudioException(502, "The studio system rejected the app's login; contact the studio administrator.", ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed unexpectedly", name);
                return new StudioException(503, "The studio system is unavailable right now.", ex);
        }
    }

    // ---- paging -------------------------------------------------------------------------------

    /// <summary>Walks Limit/Offset pages. Returns truncated=true when the page ceiling stopped the walk.</summary>
    public async Task<(List<T> Items, bool Truncated, int? Total)> Walk<T>(
        string name, Func<string, int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct, int limit = 100)
    {
        var all = new List<T>();
        int? total = null;
        for (var i = 0; i < MAX_PAGES; i++)
        {
            var offset = i * limit;
            var (items, t) = await Read(name, token => page(token, limit, offset), ct);
            total = t ?? total;
            if (items == null || items.Count == 0) return (all, false, total);
            all.AddRange(items);
            if (total.HasValue && all.Count >= total.Value) return (all, false, total);
            if (!total.HasValue && items.Count < limit) return (all, false, total);
        }
        return (all, true, total);
    }

    // ---- cached site facts --------------------------------------------------------------------

    public async Task<SiteFacts> GetFacts(CancellationToken ct)
    {
        var facts = _facts;
        if (facts != null && DateTimeOffset.UtcNow - facts.LoadedAt < FactsTtl) return facts;
        await _factsLock.WaitAsync(ct);
        try
        {
            facts = _facts;
            if (facts != null && DateTimeOffset.UtcNow - facts.LoadedAt < FactsTtl) return facts;
            try { _facts = facts = await LoadFacts(ct); }
            catch (StudioException) when (facts != null && DateTimeOffset.UtcNow - facts.LoadedAt < TimeSpan.FromHours(2))
            {
                _logger.LogWarning("Site facts refresh failed; serving the previous copy");
            }
            return facts!;
        }
        finally { _factsLock.Release(); }
    }

    private async Task<SiteFacts> LoadFacts(CancellationToken ct)
    {
        // GetSites has no SiteId on its request record: the site goes in as a header on the call.
        var siteHeader = new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", SiteId)] };
        var sites = await Read("GetSites", token => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = [SiteIdNumber],
        }, siteHeader, ct), ct);
        var tzId = sites.Sites?.FirstOrDefault(s => s.Id == SiteIdNumber)?.TimeZone ?? sites.Sites?.FirstOrDefault()?.TimeZone;
        var zone = ResolveZone(tzId);

        var locations = await Walk<Location>("GetLocations", async (token, limit, offset) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        var types = await Walk<SessionType>("GetSessionTypes", async (token, limit, offset) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = SiteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        if (locations.Truncated || types.Truncated)
            throw new StudioException(503, "The studio's offered locations or session types could not be read completely.");
        var referrals = await Read("GetClientReferralTypes", token => _client.ClientApi.GetClientReferralTypes(
            new ClientRequests.GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = token }, cancellationToken: ct), ct);

        return new SiteFacts(zone,
            locations.Items.Where(l => l.Id.HasValue).GroupBy(l => l.Id!.Value).ToDictionary(g => g.Key, g => g.First()),
            types.Items.Where(t => t.Id.HasValue).GroupBy(t => t.Id!.Value).ToDictionary(g => g.Key, g => g.First()),
            new HashSet<string>(referrals.ReferralTypes ?? [], StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow);
    }

    private static TimeZoneInfo ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new StudioException(503, "The studio's time zone is not known.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception) { }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
        }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
        }
        throw new StudioException(503, "The studio's time zone could not be resolved.");
    }
}
