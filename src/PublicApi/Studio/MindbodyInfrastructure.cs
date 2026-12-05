using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a required Mindbody setting is missing or blank.</summary>
public class MindbodyOptionsValidator : IValidateOptions<MindbodyOptions>
{
    public ValidateOptionsResult Validate(string? name, MindbodyOptions o)
    {
        var failures = new List<string>();
        void Need(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) failures.Add($"{MindbodyOptions.SectionName}:{key} is not configured.");
        }
        Need(nameof(o.ApiKey), o.ApiKey);
        Need(nameof(o.SiteId), o.SiteId);
        Need(nameof(o.Username), o.Username);
        Need(nameof(o.Password), o.Password);
        if (!string.IsNullOrWhiteSpace(o.SiteId) && !int.TryParse(o.SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            failures.Add($"{MindbodyOptions.SectionName}:SiteId must be an integer.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            failures.Add($"{MindbodyOptions.SectionName}:BaseUrl must be an absolute URL.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>An application-level refusal or failure with the HTTP status to answer with.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

/// <summary>A write whose outcome could not be established (connection failed after it may have landed).</summary>
public class UnknownOutcomeException : StudioException
{
    public UnknownOutcomeException(Exception inner) : base(504, "The studio did not confirm the request in time; retry the same request to settle it.", inner) { }
}

public static class MindbodyServiceCollectionExtensions
{
    public const string HttpClientName = "Mindbody";

    public static IServiceCollection AddStudio(this IServiceCollection services)
    {
        services.AddOptions<MindbodyOptions>().BindConfiguration(MindbodyOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodyOptions>>();
            var current = monitor.CurrentValue;
            var options = new MindbodyPublicApiClientOptions
            {
                Environment = ServerEnvironment.Production,
                // Read on every request: a rotated key applies without a restart.
                ApiKeyProvider = _ => new ValueTask<string?>(monitor.CurrentValue.ApiKey),
                Timeout = TimeSpan.FromSeconds(8),      // per attempt; the whole call is bounded by StudioGateway
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            if (!string.IsNullOrWhiteSpace(current.BaseUrl))
                options.Server.Default.Production.BaseUrl = current.BaseUrl!;   // verbatim override
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenService>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<ClaimStore>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

/// <summary>
/// Staff user token: issued once, renewed before it expires, re-issued after the renewal budget or a rejection.
/// Never persisted or logged.
/// </summary>
public class StaffTokenService
{
    private static readonly TimeSpan RenewMargin = TimeSpan.FromMinutes(30);
    private const int MaxRenewals = 7;

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StaffTokenService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;
    private string? _issuedFor;

    public StaffTokenService(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<StaffTokenService> log)
    {
        _client = client; _options = options; _log = log;
    }

    private static string Fingerprint(MindbodyOptions o) => $"{o.SiteId}\n{o.Username}\n{o.Password}";

    public void Invalidate(string? rejectedToken)
    {
        // only drop the token that was rejected, never a fresher one another caller already obtained
        if (rejectedToken is null || rejectedToken == _token) _token = null;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var o = _options.CurrentValue;
        if (_token is not null && _issuedFor == Fingerprint(o) && _expires - DateTimeOffset.UtcNow > RenewMargin)
            return _token;

        await _gate.WaitAsync(ct);
        try
        {
            o = _options.CurrentValue;
            if (_token is not null && _issuedFor != Fingerprint(o)) _token = null;   // rotated credentials
            if (_token is not null && _expires - DateTimeOffset.UtcNow > RenewMargin) return _token;

            if (_token is not null && _renewals < MaxRenewals && _expires > DateTimeOffset.UtcNow)
            {
                try
                {
                    var renewed = await _client.UserToken.RenewToken(
                        new RenewTokenRequest { SiteId = o.SiteId!, Authorization = _token }, cancellationToken: ct);
                    if (TryRead(renewed, out var t, out var exp))
                    {
                        _token = t; _expires = exp; _renewals++;
                        return _token;
                    }
                }
                catch (Exception ex) when (ex is SdkException or JsonException)
                {
                    _log.LogWarning("Staff token renewal failed ({Type}); issuing a new one.", ex.GetType().Name);
                }
                _token = null;
            }

            return await IssueAsync(o, ct);
        }
        finally { _gate.Release(); }
    }

    private static bool TryRead(IReadOnlyDictionary<string, JsonElement> d, out string token, out DateTimeOffset expires)
    {
        token = ""; expires = default;
        string? t = null; DateTimeOffset? e = null;
        foreach (var kv in d)
        {
            if (kv.Key.Equals("AccessToken", StringComparison.OrdinalIgnoreCase) && kv.Value.ValueKind == JsonValueKind.String) t = kv.Value.GetString();
            if (kv.Key.Equals("Expires", StringComparison.OrdinalIgnoreCase) && kv.Value.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(kv.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var p)) e = p;
        }
        if (string.IsNullOrEmpty(t) || e is null) return false;
        token = t; expires = e.Value; return true;
    }

    private async Task<string> IssueAsync(MindbodyOptions o, CancellationToken ct)
    {
        try
        {
            var r = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = o.SiteId!,
                Body = new IssueRequest { Username = o.Username, Password = o.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrEmpty(r.AccessToken) || r.Expires is null)
                throw new StudioException(503, "The studio did not issue a staff token.");
            _token = r.AccessToken; _expires = r.Expires.Value; _renewals = 0; _issuedFor = Fingerprint(o);
            return _token;
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _log.LogError("Studio staff login refused (HTTP {Status}); check the Mindbody credentials.", (int)ex.StatusCode);
            throw new StudioException(503, "The studio integration is not available right now.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new StudioException(502, "The studio returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex) { throw new StudioException(504, "The studio did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new StudioException(502, "The studio could not be reached.", ex); }
        catch (AuthSchemeException ex) { throw new StudioException(503, "The studio integration is not available right now.", ex); }
    }
}

/// <summary>The site's time zone, and conversion of provider times to ISO-8601 with that zone's offset.</summary>
public class SiteClock
{
    /// <summary>Provider class / availability times are offset-less site-local wall-clock values, which the SDK labels UTC.</summary>
    public const bool ProviderTimesAreSiteLocal = true;

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneAt;
    private string? _zoneFor;

    public SiteClock(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options)
    {
        _client = client; _options = options;
    }

    public async Task<TimeZoneInfo> ZoneAsync(string token, CancellationToken ct)
    {
        var siteId = _options.CurrentValue.SiteId!;
        if (_zone is not null && _zoneFor == siteId && DateTimeOffset.UtcNow - _zoneAt < TimeSpan.FromHours(24)) return _zone;
        var r = await _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = [int.Parse(siteId, CultureInfo.InvariantCulture)],
        }, new RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", siteId)] }, ct);   // GetSites' request record has no SiteId member
        var id = r.Sites?.FirstOrDefault()?.TimeZone;
        var zone = Resolve(id) ?? throw new StudioException(502, "The studio's time zone is unavailable.");
        _zone = zone; _zoneAt = DateTimeOffset.UtcNow; _zoneFor = siteId;
        return zone;
    }

    public static TimeZoneInfo? Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return null;
    }

    /// <summary>Site-local wall clock + the offset the zone has at that local time.</summary>
    public static DateTimeOffset FromLocal(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>A provider time as a site instant (with the site's offset at that moment).</summary>
    public static DateTimeOffset ToSite(DateTimeOffset providerTime, TimeZoneInfo zone) =>
        ProviderTimesAreSiteLocal
            ? FromLocal(providerTime.DateTime, zone)
            : TimeZoneInfo.ConvertTime(providerTime, zone);

    public static string Iso(DateTimeOffset v) => v.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// A date / date-time request parameter. The SDK writes the UTC text of the value and the studio reads that text as an
    /// instant, so the parameter must be the real instant of the site-local wall clock (midnight site time is not midnight Z).
    /// </summary>
    public static DateTimeOffset Param(DateTime siteLocalWall, TimeZoneInfo zone) => FromLocal(siteLocalWall, zone);

    /// <summary>
    /// A date / date-time inside a request BODY. Unlike query parameters, the studio reads the clock text of a body value as the
    /// site-local wall clock and ignores the offset, so the value carries the wall clock with a zero offset (verified in the sandbox).
    /// </summary>
    public static DateTimeOffset BodyWall(DateTime siteLocalWall) =>
        new(DateTime.SpecifyKind(siteLocalWall, DateTimeKind.Unspecified), TimeSpan.Zero);
}

/// <summary>
/// Fronts the SDK: every call carries the site id and a staff token, runs under one deadline,
/// re-issues the token once on a 401, and turns SDK failures into <see cref="StudioException"/>.
/// </summary>
public class StudioGateway
{
    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenService _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StudioGateway> _log;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenService tokens, IOptionsMonitor<MindbodyOptions> options, ILogger<StudioGateway> log)
    {
        _client = client; _tokens = tokens; _options = options; _log = log;
    }

    public string SiteId => _options.CurrentValue.SiteId!;
    public MindbodyPublicApiClient Client => _client;

    public static RequestOptions NoRetry { get; } = new() { MaxRetries = 0 };

    /// <summary>Runs a read. <paramref name="call"/> receives the site id and the staff token.</summary>
    public Task<T> ReadAsync<T>(Func<MindbodyPublicApiClient, string, string, CancellationToken, Task<T>> call, CancellationToken ct) => RunAsync(call, ct, write: false);

    /// <summary>Runs a write: a connection failure surfaces as <see cref="UnknownOutcomeException"/> for the caller to settle.</summary>
    public Task<T> WriteAsync<T>(Func<MindbodyPublicApiClient, string, string, CancellationToken, Task<T>> call, CancellationToken ct) => RunAsync(call, ct, write: true);

    private async Task<T> RunAsync<T>(Func<MindbodyPublicApiClient, string, string, CancellationToken, Task<T>> call, CancellationToken ct, bool write)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(_client, SiteId, token, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _log.LogWarning("Studio call rejected the staff token; issuing a new one.");
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex) { throw Translate(ex, ex.StatusCode, ex.Error); }
            catch (ResponseDeserializationException ex)
            {
                // an unreadable 2xx means a write's outcome is unknown; an unreadable error body keeps the provider's refusal
                if (write && (int)ex.StatusCode is >= 200 and < 300) throw new UnknownOutcomeException(ex);
                throw new StudioException((int)ex.StatusCode is >= 400 and < 500 ? 422 : 502, "The studio returned a response that could not be processed.", ex);
            }
            catch (SdkTimeoutException ex)
            {
                if (write) throw new UnknownOutcomeException(ex);
                throw new StudioException(504, "The studio did not answer in time.", ex);
            }
            catch (SdkConnectionException ex)
            {
                if (write) throw new UnknownOutcomeException(ex);
                throw new StudioException(502, "The studio could not be reached.", ex);
            }
            catch (AuthSchemeException ex) { throw new StudioException(503, "The studio integration is not available right now.", ex); }
        }
    }

    public static string? ProviderCode(RawError raw)
    {
        try { return raw.ReadAsJson<ApiErrorResponseModel>()?.Error?.Code; } catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private StudioException Translate(Exception inner, HttpStatusCode status, RawError raw)
    {
        string? message = null, code = null;
        try
        {
            var m = raw.ReadAsJson<ApiErrorResponseModel>()?.Error;
            message = m?.Message; code = m?.Code;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        _log.LogWarning("Studio call refused: HTTP {Status}, code {Code}", (int)status, code);
        var code32 = (int)status;
        if (code32 is 401 or 403) return new StudioException(502, "The studio integration is not authorised for this call.", inner);
        if (code32 == 429) return new StudioException(503, "The studio is busy; try again shortly.", inner);
        if (code32 == 404) return new StudioException(404, string.IsNullOrWhiteSpace(message) ? "Not found." : message!, inner);
        if (code32 is >= 400 and < 500) return new StudioException(422, string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!, inner);
        return new StudioException(502, "The studio had a problem processing the request.", inner);
    }
}
