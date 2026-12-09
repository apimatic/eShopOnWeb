using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using Mb = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place the app talks to Mindbody. Adds the site id and staff token to every call, converts SDK failures
/// into <see cref="StudioException"/>, and never lets the SDK resend a write (the app owns write retry).
/// </summary>
public sealed class MindbodyGateway
{
    public const int PageSize = 100;
    private const int MaxPages = 30;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly StudioTokenService _tokens;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, StudioTokenService tokens,
        IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _tokens = tokens;
        _cache = cache;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId;

    /// <summary>Runs one SDK call with a live token. Writes pass <c>write: true</c> (no SDK retry, unknown outcome on a lost connection).</summary>
    public async Task<T> RunAsync<T>(string operation, bool write, Func<string, RequestOptions?, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await _tokens.GetTokenAsync(ct);
                return await call(token, write ? NoRetry : null);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && token != null)
            {
                // The token was refused (revoked or expired early): nothing was processed. Issue a new one and go again.
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(operation, write, ex);
            }
        }
    }

    private StudioException Translate(string operation, bool write, Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
            {
                var body = SafeRead(api.Error);
                _logger.LogWarning("Mindbody {Operation} refused: HTTP {Status} {Code} {Reason}", operation, (int)api.StatusCode, body.Code, body.ReasonCode);
                return FromStatus(api.StatusCode, body.Message);
            }
            case ApiException<MindbodyPublicApi.Errors.IssueTokenError> tokenError:
                _logger.LogError("Mindbody token issue failed: HTTP {Status}", (int)tokenError.StatusCode);
                return new StudioException(502, "The studio service rejected the app's credentials.", ex);
            case ResponseDeserializationException bad:
                _logger.LogError(bad, "Mindbody {Operation} returned an unreadable body (HTTP {Status})", operation, (int)bad.StatusCode);
                if (write && (int)bad.StatusCode is >= 200 and < 300) return new StudioOutcomeUnknownException(ex);
                return FromStatus(bad.StatusCode, null);
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody {Operation} connection failed", operation);
                if (write) return new StudioOutcomeUnknownException(ex);
                return new StudioException((int)HttpStatusCode.GatewayTimeout, "The studio service did not answer. Please try again.", ex);
            case ApiException other:
                return FromStatus(other.StatusCode, null);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials missing or unusable");
                return new StudioException(502, "The studio service is not available.", ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed unexpectedly", operation);
                return new StudioException(502, "The studio service is not available.", ex);
        }
    }

    private static StudioException FromStatus(HttpStatusCode status, string? message)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio could not carry out the request." : message!;
        return code switch
        {
            400 => new StudioException(400, reason),
            404 => new StudioException(404, reason),
            409 => new StudioException(409, reason),
            401 or 403 => new StudioException(502, "The studio service is not available."),
            429 => new StudioException(503, "The studio service is busy. Please try again."),
            >= 400 and < 500 => new StudioException(422, reason),
            _ => new StudioException(502, "The studio service is not available."),
        };
    }

    private static (string? Message, string? Code, string? ReasonCode) SafeRead(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return (S("Message"), S("Code"), S("ReasonCode"));
            }
        }
        catch (JsonException)
        {
        }

        return (null, null, null);
    }

    // ---- reference data (cached) ------------------------------------------------------------------------

    public Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct) =>
        CachedAsync("mb:zone", async () =>
        {
            // GetSites has no SiteId member on its request record, but the API refuses it without the SiteId header.
            var siteHeader = new RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _settings.SiteId)] };
            var response = await RunAsync("GetSites", false, (t, o) => _client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    Authorization = t,
                    RequestSiteIds = [int.Parse(_settings.SiteId)]
                }, siteHeader, ct), ct);
            var id = response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id)) throw new StudioException(502, "The studio's time zone is not available.");
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, "The studio's time zone is not recognised.", ex);
            }
        });

    public Task<IReadOnlyList<Mb.Location>> GetLocationsAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<Mb.Location>>("mb:locations", async () =>
        {
            var (items, complete) = await PageAsync<Mb.Location>(async (offset, token) =>
            {
                var r = await RunAsync("GetLocations", false, (t, o) => _client.SiteApi.GetLocations(
                    new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
                    {
                        SiteId = _settings.SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset
                    }, o, token), token);
                return ((IReadOnlyList<Mb.Location>)(r.Locations ?? []), r.PaginationResponse?.TotalResults);
            }, ct);
            if (!complete) throw new StudioException(503, "The studio's locations could not be fully read.");
            return items;
        });

    public Task<IReadOnlyList<Mb.SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<Mb.SessionType>>("mb:sessiontypes", async () =>
        {
            var (items, complete) = await PageAsync<Mb.SessionType>(async (offset, token) =>
            {
                var r = await RunAsync("GetSessionTypes", false, (t, o) => _client.SiteApi.GetSessionTypes(
                    new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                    {
                        SiteId = _settings.SiteId, Authorization = t, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset
                    }, o, token), token);
                return ((IReadOnlyList<Mb.SessionType>)(r.SessionTypes ?? []), r.PaginationResponse?.TotalResults);
            }, ct);
            if (!complete) throw new StudioException(503, "The studio's session types could not be fully read.");
            return items;
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<string>>("mb:referrals", async () =>
        {
            var r = await RunAsync("GetClientReferralTypes", false, (t, o) => _client.ClientApi.GetClientReferralTypes(
                new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = _settings.SiteId, Authorization = t }, o, ct), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<string>>("mb:requiredfields", async () =>
        {
            var r = await RunAsync("GetRequiredClientFields", false, (t, o) => _client.ClientApi.GetRequiredClientFields(
                new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest { SiteId = _settings.SiteId, Authorization = t }, o, ct), ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
        });

    private async Task<T> CachedAsync<T>(string key, Func<Task<T>> load) where T : notnull
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, ReferenceTtl);
        return value;
    }

    // ---- paging -----------------------------------------------------------------------------------------

    /// <summary>Walks Limit/Offset pages; returns what it read and whether it reached the end.</summary>
    public async Task<(List<T> Items, bool Complete)> PageAsync<T>(
        Func<int, CancellationToken, Task<(IReadOnlyList<T> Page, int? Total)>> read, CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await read(page * PageSize, ct);
            all.AddRange(items);
            if (items.Count == 0) return (all, true);
            if (total is { } t ? (page + 1) * PageSize >= t : items.Count < PageSize) return (all, true);
        }

        return (all, false);
    }
}
