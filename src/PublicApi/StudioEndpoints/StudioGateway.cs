using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place the app talks to Mindbody: adds the staff token, and turns every SDK failure into either a
/// <see cref="StudioException"/> (caller-safe status + reason) or, for a write whose outcome is unknown, an
/// <see cref="AmbiguousWriteException"/>.
/// </summary>
public class StudioGateway
{
    /// <summary>The total budget for one request from the app.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan ZoneCacheLife = TimeSpan.FromHours(24);

    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioGateway> _logger;
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoaded;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>Reads: one SDK retry and a short per-attempt timeout (the request deadline bounds the sum).</summary>
    public static readonly RequestOptions ReadOptions = new() { MaxRetries = 1, Timeout = TimeSpan.FromSeconds(6) };

    /// <summary>
    /// Reads without a staff token (the consumer view). The request records default <c>Authorization</c> to an empty
    /// string, which the HTTP stack refuses as a header value, so the header is removed for the call.
    /// </summary>
    public static readonly RequestOptions AnonReadOptions = new()
    {
        MaxRetries = 1,
        Timeout = TimeSpan.FromSeconds(6),
        Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null) },
    };

    /// <summary>Writes are never resent by the SDK: the app settles an unknown outcome itself.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(10) };

    // ---- calls ---------------------------------------------------------------------------------------

    /// <summary>A read. With <paramref name="staff"/> the staff token is sent; a refused token is replaced and the read retried once.</summary>
    public async Task<T> ReadAsync<T>(Func<string, CancellationToken, Task<T>> call, bool staff, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string token = string.Empty;
            try
            {
                if (staff) token = await GetTokenAsync(ct);
                return await call(token, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
            {
                if (staff && attempt == 0 && IsAuthRefusal(ex))
                {
                    _tokens.Invalidate(token);
                    continue;
                }
                throw Translate(ex, 422);
            }
        }
    }

    /// <summary>A write with the staff token. Never retried here.</summary>
    public async Task<T> WriteAsync<T>(Func<string, CancellationToken, Task<T>> call, int refusalStatus, CancellationToken ct)
    {
        string token = string.Empty;
        try
        {
            token = await GetTokenAsync(ct);
            return await call(token, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
        {
            if (IsAuthRefusal(ex)) _tokens.Invalidate(token);
            if (IsUnknownOutcome(ex))
            {
                _logger.LogWarning(ex, "Studio write outcome unknown: {Message}", ex.Message);
                throw new AmbiguousWriteException(ex);
            }
            throw Translate(ex, refusalStatus);
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        try
        {
            return await _tokens.GetAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not obtain the studio staff token.");
            throw StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
        }
    }

    // ---- site time zone --------------------------------------------------------------------------------

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _zoneLoaded < ZoneCacheLife) return _zone;

        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _zoneLoaded < ZoneCacheLife) return _zone;

            var siteId = int.Parse(SiteId);
            var response = await ReadAsync((_, c) => Client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest { RequestSiteIds = new[] { siteId } },
                AnonReadOptions, c), staff: false, ct);

            var id = response.Sites is { Count: > 0 } ? response.Sites[0].TimeZone : null;
            _zone = ResolveZone(id) ?? throw StudioException.Unavailable("The studio's time zone is not known.");
            _zoneLoaded = _time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _zoneGate.Release();
        }
    }

    private static TimeZoneInfo? ResolveZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }

        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
        }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
        }
        return null;
    }

    // ---- error translation -----------------------------------------------------------------------------

    private static bool IsAuthRefusal(Exception ex) =>
        ex is AuthSchemeException || (ex is ApiException api && api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300, // succeeded on the wire, unreadable
        ApiException => false,
        SdkConnectionException => true, // includes SdkTimeoutException
        _ => false,
    };

    /// <summary>
    /// One mapping for every SDK failure. <paramref name="refusalStatus"/> is the status a provider "no" (400)
    /// becomes for this call; our own credentials, quota and outages are never blamed on the caller.
    /// </summary>
    public StudioException Translate(Exception ex, int refusalStatus)
    {
        switch (ex)
        {
            case ApiException api:
            {
                var (code, message) = ReadProviderError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Studio call refused: HTTP {Status} {Code} {Message}", status, code, message);

                if (api is ResponseDeserializationException || status is 401 or 403 or 408 or 425 or 429 || status >= 500)
                    return StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
                if (status == 404)
                    return StudioException.NotFound("not_found", string.IsNullOrWhiteSpace(message) ? "The studio does not know that item." : message!);

                var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
                if (((code ?? "") + message).Contains("payment", StringComparison.OrdinalIgnoreCase))
                    return new StudioException(402, "payment_required", reason, ex);
                return new StudioException(refusalStatus, string.IsNullOrWhiteSpace(code) ? "studio_refused" : code!, reason, ex);
            }
            case SdkException sdk:
                _logger.LogError(sdk, "Studio call failed: {Message}", sdk.Message);
                return StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio.");
                return StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
        }
    }

    private static (string? Code, string? Message) ReadProviderError(ApiException api)
    {
        if (api is not ApiException<RawError> raw) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (Exception) { }
        return (null, null);
    }
}
