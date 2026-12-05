using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: a long-lived SDK client, a staff-token provider that renews
/// itself so the process can run for weeks, the site's time zone, and one error-translation ladder.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(20);

    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId!;

    public MindbodyGateway(MindbodySettings settings, ILoggerFactory loggerFactory, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _logger = loggerFactory.CreateLogger<MindbodyGateway>();
        var options = new MindbodyPublicApiClientOptions
        {
            ApiKey = settings.ApiKey,
            Environment = ServerEnvironment.Production,
            Timeout = TimeSpan.FromSeconds(8),
            Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) },
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
        };
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Default.Production.BaseUrl = settings.BaseUrl;
        }
        var http = new HttpClient(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        Client = new MindbodyPublicApiClient(http, options);
    }

    /// <summary>
    /// Runs <paramref name="call"/> with a valid staff token. A provider auth rejection drops the cached
    /// token and retries once with a fresh one. SDK failures leave as <see cref="StudioException"/>.
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(token, ct);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Mindbody rejected the staff token ({Code}); issuing a new one", ErrorCode(ex.Error));
                if (_token == token) { _token = null; }
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw Translate(ex);
            }
        }
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var t = _token;
        if (t != null && _tokenExpires - DateTimeOffset.UtcNow > TokenMargin) return t;
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token != null && _tokenExpires - DateTimeOffset.UtcNow > TokenMargin) return _token;
            try
            {
                var issued = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(issued.AccessToken))
                {
                    throw new StudioException(503, "The studio system did not issue an access token.");
                }
                _token = issued.AccessToken;
                _tokenExpires = issued.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
                return _token;
            }
            catch (ApiException<IssueTokenError> ex)
            {
                _logger.LogError("Mindbody token issue failed with HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(503, "The studio system is not available right now.", ex);
            }
            catch (SdkException ex)
            {
                throw Translate(ex);
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>The site's time zone (cached); every time the app returns is expressed in it.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone != null && DateTimeOffset.UtcNow - _zoneFetched < ZoneTtl) return _zone;
        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone != null && DateTimeOffset.UtcNow - _zoneFetched < ZoneTtl) return _zone;
            var id = await CallAsync(async (token, c) =>
            {
                // GetSites has no SiteId member on its request record, but the provider needs the site header.
                var r = await Client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = [int.Parse(_settings.SiteId!)]
                }, new MindbodyPublicApi.Core.RequestOptions
                {
                    Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _settings.SiteId)]
                }, c);
                return r.Sites?.Find(s => s.TimeZone != null)?.TimeZone;
            }, ct);
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new StudioException(502, "The studio's time zone is not known.");
            }
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, "The studio's time zone could not be resolved.", ex);
            }
            _zoneFetched = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _zoneGate.Release();
        }
    }

    public static string? ErrorCode(RawError raw)
    {
        try { return raw.ReadAsJson<ErrorEnvelope>()?.Error?.Code; } catch (Exception) { return null; }
    }

    private static string? ErrorMessage(RawError raw)
    {
        try { return raw.ReadAsJson<ErrorEnvelope>()?.Error?.Message; } catch (Exception) { return null; }
    }

    private sealed class ErrorEnvelope
    {
        public ErrorBody? Error { get; set; }
    }

    private sealed class ErrorBody
    {
        public string? Message { get; set; }
        public string? Code { get; set; }
    }

    /// <summary>
    /// One ladder for every SDK failure. A provider 4xx about the caller's request comes back as a 4xx with
    /// the provider's reason; our credentials, quota, transport failures and unknowns are 5xx.
    /// </summary>
    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                var code = ErrorCode(api.Error);
                var msg = ErrorMessage(api.Error);
                _logger.LogWarning("Mindbody answered HTTP {Status} code {Code}: {Message}", (int)api.StatusCode, code, msg);
                var status = (int)api.StatusCode;
                if (status is 401 or 403) return new StudioException(502, "The studio system refused this request.", ex);
                if (status == 429) return new StudioException(503, "The studio system is busy, try again shortly.", ex);
                if (status is >= 400 and < 500)
                {
                    return new StudioException(status == 404 ? 404 : status == 409 ? 409 : 400,
                        $"{code ?? "Rejected"}: {msg ?? "the studio system rejected the request"}", ex);
                }
                return new StudioException(502, "The studio system failed to answer.", ex);
            case ResponseDeserializationException rd:
                _logger.LogError(rd, "Mindbody sent a body that could not be read (HTTP {Status})", (int)rd.StatusCode);
                return new StudioException(502, "The studio system sent a response that could not be processed.", ex);
            case SdkTimeoutException:
                return new StudioException(504, "The studio system did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or were not applied");
                return new StudioException(503, "The studio system is not available right now.", ex);
            default:
                return new StudioException(502, "The studio system call failed.", ex);
        }
    }

    /// <summary>True when the failure leaves a write's outcome unknown: it may have landed.</summary>
    public static bool IsUnknownOutcome(Exception ex)
    {
        return ex is SdkConnectionException
            || (ex is ResponseDeserializationException rd && (int)rd.StatusCode is >= 200 and < 300);
    }
}
