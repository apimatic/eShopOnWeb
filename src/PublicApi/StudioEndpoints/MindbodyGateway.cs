using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place the Mindbody SDK is called from: owns the long-lived client, the staff user token,
/// the call budget and the translation of SDK failures into <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan ZoneRefresh = TimeSpan.FromHours(6);

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _zoneLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoaded;

    public MindbodyPublicApiClient Client { get; }

    public MindbodyGateway(IOptionsMonitor<MindbodySettings> settings, TimeProvider time,
        ILoggerFactory loggerFactory)
    {
        _settings = settings;
        _time = time;
        _logger = loggerFactory.CreateLogger<MindbodyGateway>();

        var current = settings.CurrentValue;
        var options = new MindbodyPublicApiClientOptions
        {
            ApiKeyProvider = _ => new ValueTask<string?>(_settings.CurrentValue.ApiKey),
            Timeout = TimeSpan.FromSeconds(8),
            Retry = new RetryOptions { MaxRetries = 2 },
            TimeProvider = time,
            Logging = new LoggingOptions { LoggerFactory = loggerFactory },
        };
        if (!string.IsNullOrWhiteSpace(current.BaseUrl))
            options.Server.Default.Production.BaseUrl = current.BaseUrl!;

        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        Client = new MindbodyPublicApiClient(
            new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }, options);
    }

    /// <summary>The last loaded site zone (call <see cref="GetZoneAsync"/> first).</summary>
    public TimeZoneInfo? CachedZone => _zone;

    public string SiteId => _settings.CurrentValue.SiteId!;

    // ---------------------------------------------------------------- site zone

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is { } z && _time.GetUtcNow() - _zoneLoaded < ZoneRefresh) return z;
        await _zoneLock.WaitAsync(ct);
        try
        {
            if (_zone is { } z2 && _time.GetUtcNow() - _zoneLoaded < ZoneRefresh) return z2;
            try
            {
                var id = int.Parse(SiteId, System.Globalization.CultureInfo.InvariantCulture);
                var sites = await Run(false, false, (_, ro, c) => Client.SiteApi.GetSites(
                    new GetSitesOperationRequest { RequestSiteIds = [id] }, ro, c), ct);
                string? tz = null;
                foreach (var s in sites.Sites ?? []) if (s.Id == id) tz = s.TimeZone;
                if (string.IsNullOrWhiteSpace(tz))
                    throw new StudioException(502, "The studio did not report its time zone.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
                _zoneLoaded = _time.GetUtcNow();
            }
            catch (Exception ex) when (_zone is not null && ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not refresh the studio time zone; keeping {Zone}", _zone.Id);
                _zoneLoaded = _time.GetUtcNow() - ZoneRefresh + TimeSpan.FromMinutes(5);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, "The studio's time zone is not recognised.", false, ex);
            }
            return _zone!;
        }
        finally { _zoneLock.Release(); }
    }

    // ---------------------------------------------------------------- staff token

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is { } t && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin) return t;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is { } t2 && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin) return t2;
            var s = _settings.CurrentValue;
            IssueResponse issued;
            try
            {
                issued = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, new RequestOptions { MaxRetries = 1 }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _token = null;
                throw Translate(ex, false);
            }
            if (string.IsNullOrWhiteSpace(issued.AccessToken))
                throw new StudioException(502, "The studio did not issue a staff token.");
            _token = issued.AccessToken;
            _tokenExpires = issued.Expires ?? _time.GetUtcNow().AddHours(2);
            return _token;
        }
        finally { _tokenLock.Release(); }
    }

    private void DropToken(string used)
    {
        if (_token == used) _token = null;
    }

    // ---------------------------------------------------------------- calls

    /// <summary>A read with the staff token: bounded, SDK retries on.</summary>
    public Task<T> Read<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct) =>
        Run(false, true, call, ct);

    /// <summary>A write with the staff token: its own budget (a hang-up never cuts it), SDK retries off.</summary>
    public Task<T> Write<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct) =>
        Run(true, true, call, ct);

    private async Task<T> Run<T>(bool write, bool withToken,
        Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var options = new RequestOptions
        {
            MaxRetries = write ? 0 : 2,
            // the site list is public: send no (empty) authorization header
            Headers = withToken ? null : [new HeaderParam("authorization", null)],
        };
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);

        for (var attempt = 0; ; attempt++)
        {
            var token = "";
            try
            {
                if (withToken) token = await GetTokenAsync(cts.Token);
                return await call(token, options, cts.Token);
            }
            catch (StudioException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !write) { throw; }
            catch (OperationCanceledException ex)
            {
                throw new StudioException(503, "The studio did not answer in time.", write, ex);
            }
            catch (ApiException api) when (withToken && attempt == 0 && (int)api.StatusCode is 401 or 403)
            {
                // an expired or revoked staff token: issue a new one and try once more
                DropToken(token);
                _logger.LogWarning("Studio rejected the staff token ({Status}); reissuing", (int)api.StatusCode);
            }
            catch (Exception ex)
            {
                throw Translate(ex, write);
            }
        }
    }

    // ---------------------------------------------------------------- failures

    private StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var reason = ReadReason(api);
                _logger.LogWarning("Studio call {Method} {Path} failed with {Status}: {Reason}",
                    api.Method, api.RequestUri?.AbsolutePath, status, reason);
                if (api is ResponseDeserializationException)
                    return new StudioException(502, "The studio returned a response that could not be processed.",
                        write && status is >= 200 and < 300, ex);
                return status switch
                {
                    404 => new StudioException(404, reason, false, ex),
                    409 => new StudioException(409, reason, false, ex),
                    401 or 403 => new StudioException(502, "The studio refused our credentials or permissions.", false, ex),
                    429 => new StudioException(503, "The studio is busy; try again shortly.", write, ex),
                    >= 400 and < 500 => new StudioException(400, reason, false, ex),
                    _ => new StudioException(502, "The studio had an error.", write, ex),
                };
            case SdkTimeoutException:
                return new StudioException(503, "The studio did not answer in time.", write, ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio could not be reached.", write, ex);
            case AuthSchemeException:
                return new StudioException(502, "The studio credentials are not configured.", false, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio");
                return new StudioException(502, "The studio call failed.", write, ex);
        }
    }

    private static string ReadReason(ApiException api)
    {
        if (api is ApiException<RawError> raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object
                    && e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(m.GetString()))
                    return m.GetString()!;
            }
            catch (JsonException) { }
        }
        return $"The studio refused the request ({(int)api.StatusCode}).";
    }
}
