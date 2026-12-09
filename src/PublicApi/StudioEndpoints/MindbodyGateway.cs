using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: holds the staff user token (re-issued before it expires, so the app can run for
/// weeks), bounds every call with one total budget, and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    // The whole of one caller request must finish inside this; the SDK's own timeout/retries only bound single attempts.
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TokenFallbackLifetime = TimeSpan.FromHours(1);
    public const int PageSize = 200;
    public const int MaxPages = 25;

    private readonly MindbodyPublicApiClient _client;
    private readonly IConfiguration _configuration;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenValidUntil = DateTimeOffset.MinValue;

    public MindbodyGateway(MindbodyPublicApiClient client, IConfiguration configuration, IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _configuration = configuration;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;

    // Read on every use so a rotated value is picked up without a restart.
    public string SiteId => _configuration[$"{MindbodySettings.SectionName}:SiteId"]!;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    /// <summary>Runs one Mindbody operation: staff token, total budget, one re-issue on 401/403, uniform error mapping.</summary>
    public async Task<T> CallAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> operation, bool write, CancellationToken ct, bool asStaff = true)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TotalBudget);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                // Without a staff token the call is made in the provider's consumer mode (a shopper acting for themselves).
                var token = asStaff ? await GetTokenAsync(budget.Token) : null!;
                try
                {
                    // Writes are never resent by the SDK (the app owns retries through its claim + reconcile).
                    return await operation(token, write ? NoRetry : null, budget.Token);
                }
                catch (ApiException ex) when (asStaff && attempt == 0 && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
                {
                    // The token was revoked or expired early: the call was refused, so it is safe to issue a new token and go again.
                    _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                    InvalidateToken(token);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new StudioException(503, "The studio system did not answer in time.", ex, outcomeUnknown: write);
        }
        catch (StudioException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Translate(ex, write);
        }
    }

    private StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var (code, message) = ReadError(api);
                _logger.LogWarning("Mindbody answered {Status} code {Code}", status, code);
                if (status is 401 or 403)
                    return new StudioException(503, "The studio system is not available right now.", ex);
                if (status is 429 or >= 500)
                    return new StudioException(503, "The studio system is temporarily unavailable.", ex, outcomeUnknown: write && status >= 500);
                if (api is ResponseDeserializationException)
                    return new StudioException(503, "The studio system sent an answer that could not be read.", ex, outcomeUnknown: write);
                return new StudioException(status == 404 ? 404 : 422, string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message, ex);
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody call timed out");
                return new StudioException(503, "The studio system did not answer in time.", ex, outcomeUnknown: write);
            case SdkConnectionException:
                _logger.LogWarning("Mindbody call failed on the connection");
                return new StudioException(503, "The studio system could not be reached.", ex, outcomeUnknown: write);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or were not applied");
                return new StudioException(503, "The studio system is not available right now.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(503, "The studio system is not available right now.", ex, outcomeUnknown: write);
        }
    }

    private static (string? Code, string? Message) ReadError(ApiException api)
    {
        try
        {
            if (api is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    return (code, msg);
                }
            }
        }
        catch (Exception)
        {
            // a body that is not the documented error shape: fall back to the generic reason
        }
        return (null, null);
    }

    private void InvalidateToken(string token)
    {
        if (_token == token)
            _tokenValidUntil = DateTimeOffset.MinValue;
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is { } t && DateTimeOffset.UtcNow < _tokenValidUntil)
            return t;

        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token is { } t2 && DateTimeOffset.UtcNow < _tokenValidUntil)
                return t2;

            // Username and password are read now, not at start-up, so a rotated password takes effect at the next issue.
            var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = SiteId,
                Body = new IssueRequest
                {
                    Username = _configuration[$"{MindbodySettings.SectionName}:Username"],
                    Password = _configuration[$"{MindbodySettings.SectionName}:Password"],
                },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio system is not available right now.");

            var expires = response.Expires is { } e ? e.ToUniversalTime() : DateTimeOffset.UtcNow + TokenFallbackLifetime;
            _token = response.AccessToken;
            _tokenValidUntil = expires - TokenSafetyMargin;
            if (_tokenValidUntil <= DateTimeOffset.UtcNow)
                _tokenValidUntil = DateTimeOffset.UtcNow.AddMinutes(1);
            return _token;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Mindbody refused to issue a staff token ({Status})", (int)ex.StatusCode);
            throw new StudioException(503, "The studio system is not available right now.", ex);
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>Reads every page of a list; stops at the page cap and says so.</summary>
    public async Task<(List<TItem> Items, bool Partial)> ReadAllAsync<TItem>(
        Func<int, int, Task<(IReadOnlyList<TItem>? Items, int? Total)>> page)
    {
        var all = new List<TItem>();
        for (var i = 0; i < MaxPages; i++)
        {
            var offset = i * PageSize;
            var (items, total) = await page(PageSize, offset);
            var count = items?.Count ?? 0;
            if (items != null)
                all.AddRange(items);
            if (count == 0 || count < PageSize || (total.HasValue && offset + count >= total.Value))
                return (all, false);
        }
        return (all, true);
    }

    // ---- reference data (cached, never cached when cut short) ----

    public async Task<TimeZoneInfo> GetSiteTimeZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:tz", out TimeZoneInfo? cached) && cached != null)
            return cached;

        var sites = await CallAsync((token, opts, c) => _client.SiteApi.GetSites(
            new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest { Authorization = token },
            // GetSites has no SiteId member on its request record, but the provider needs the header to match the token's site.
            new RequestOptions { Headers = new[] { new HeaderParam("SiteId", SiteId) }, MaxRetries = opts?.MaxRetries },
            c), write: false, ct);

        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo? tz = null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { tz = TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        if (tz == null)
        {
            _logger.LogError("The studio's time zone could not be determined");
            throw new StudioException(503, "The studio's time zone is not available right now.");
        }
        _cache.Set("mb:tz", tz, TimeSpan.FromHours(1));
        return tz;
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        Cached("mb:locations", async () =>
        {
            return await ReadAllAsync<Location>(async (limit, offset) =>
            {
                var r = await CallAsync((t, o, c) => _client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
                { SiteId = SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset }, o, c), false, ct);
                return (r.Locations, r.PaginationResponse?.TotalResults);
            });
        });

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        Cached("mb:sessiontypes", async () =>
        {
            return await ReadAllAsync<SessionType>(async (limit, offset) =>
            {
                var r = await CallAsync((t, o, c) => _client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                { SiteId = SiteId, Authorization = t, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, o, c), false, ct);
                return (r.SessionTypes, r.PaginationResponse?.TotalResults);
            });
        });

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:referrals", out IReadOnlyList<string>? cached) && cached != null)
            return cached;
        var r = await CallAsync((t, o, c) => _client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = t }, o, c), false, ct);
        IReadOnlyList<string> list = r.ReferralTypes ?? new List<string>();
        _cache.Set("mb:referrals", list, TimeSpan.FromMinutes(10));
        return list;
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:reqfields", out IReadOnlyList<string>? cached) && cached != null)
            return cached;
        var r = await CallAsync((t, o, c) => _client.ClientApi.GetRequiredClientFields(
            new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = t }, o, c), false, ct);
        IReadOnlyList<string> list = r.RequiredClientFields ?? new List<string>();
        _cache.Set("mb:reqfields", list, TimeSpan.FromMinutes(10));
        return list;
    }

    /// <summary>Drops cached reference lists so the next read goes to Mindbody (used before answering "not offered").</summary>
    public void ForgetReferenceData()
    {
        foreach (var k in new[] { "mb:locations", "mb:sessiontypes", "mb:referrals", "mb:reqfields" })
            _cache.Remove(k);
    }

    private async Task<IReadOnlyList<T>> Cached<T>(string key, Func<Task<(List<T> Items, bool Partial)>> load)
    {
        if (_cache.TryGetValue(key, out IReadOnlyList<T>? cached) && cached != null)
            return cached;
        var (items, partial) = await load();
        if (partial)
            throw new StudioException(503, "The studio's reference data is incomplete right now; try again later.");
        _cache.Set(key, (IReadOnlyList<T>)items, TimeSpan.FromMinutes(10));
        return items;
    }
}
