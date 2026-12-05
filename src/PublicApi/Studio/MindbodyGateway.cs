using System;
using System.Globalization;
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
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to the SDK client: owns the staff token (issued on demand, re-issued before it
/// expires and after a 401, so a process that runs for weeks keeps working), the site time zone, and the
/// translation of SDK failures into <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SiteZoneLifetime = TimeSpan.FromHours(6);

    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _zoneLock = new(1, 1);

    private string? _token;
    private DateTimeOffset _tokenExpires;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId!;
    /// <summary>The site zone; every flow that sends dates has resolved it via <see cref="GetSiteZoneAsync"/> first.</summary>
    public TimeZoneInfo LoadedZone => _zone ?? throw new InvalidOperationException("The site time zone has not been resolved yet.");
    public TimeProvider Time => _time;

    /// <summary>Reads: the SDK may resend once on a transient failure.</summary>
    public static RequestOptions ReadOptions { get; } = new RequestOptions { MaxRetries = 1 };
    /// <summary>Writes are never resent by the SDK; the application owns every resend.</summary>
    public static RequestOptions WriteOptions { get; } = new RequestOptions { MaxRetries = 0 };

    public async Task<string> GetTokenAsync(CancellationToken ct, bool forceNew = false)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (!forceNew && _token is not null && _tokenExpires - now > TokenRefreshMargin)
                return _token;

            IssueResponse issued;
            try
            {
                issued = await Client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, WriteOptions, ct);
            }
            catch (SdkException ex)
            {
                _logger.LogError("Mindbody staff token could not be issued: {Error}", ex.GetType().Name);
                var translated = Translate(ex);
                if (translated is StudioException { StatusCode: 503 or 504 }) throw translated;
                throw new StudioException(502, "The studio system refused the service login.", ex);
            }
            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new StudioException(502, "The studio system returned no access token.");
            _token = issued.AccessToken;
            _tokenExpires = issued.Expires ?? now.AddHours(23);
            _logger.LogInformation("Issued a new Mindbody staff token valid until {Expires:o}.", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Runs one Mindbody call with the staff token; when the provider answers 401 (token expired or revoked, so
    /// nothing was processed) the token is re-issued and the call is sent once more.
    /// </summary>
    public async Task<T> WithToken<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && ex is not ResponseDeserializationException)
        {
            _logger.LogWarning("Mindbody answered 401; re-issuing the staff token and sending once more.");
            token = await GetTokenAsync(ct, forceNew: true);
            return await call(token);
        }
    }

    /// <summary>The studio's zone, resolved from the site and cached with an expiry.</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _zoneFetched < SiteZoneLifetime) return _zone;
        await _zoneLock.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _zoneFetched < SiteZoneLifetime) return _zone;
            var response = await Guard(() => WithToken(token => Client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = [int.Parse(SiteId, CultureInfo.InvariantCulture)],
                }, new RequestOptions { MaxRetries = 1, Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId)] }, ct), ct), ct);
            var name = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(502, "The studio did not report its time zone.");
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, $"The studio's time zone '{name}' is not known to this server.", ex);
            }
            _zoneFetched = _time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _zoneLock.Release();
        }
    }

    /// <summary>Maps SDK failures of a read (or of a write whose outcome is already settled) to a StudioException.</summary>
    public async Task<T> Guard<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            var translated = Translate(ex);
            if (ReferenceEquals(translated, ex)) throw;
            throw translated;
        }
    }

    public Exception Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ResponseDeserializationException r:
                _logger.LogError(r, "Mindbody returned an unreadable body (HTTP {Status}).", (int)r.StatusCode);
                return new StudioException(502, "The studio system returned a response that could not be processed.", r);
            case ApiException api:
                var (code, message) = ReadError(api);
                _logger.LogWarning("Mindbody refused {Method} (HTTP {Status}, code {Code}): {Message}",
                    api.Method, (int)api.StatusCode, code, message);
                var status = (int)api.StatusCode;
                return status switch
                {
                    401 or 403 => new StudioException(502, "The studio system is unavailable.", ex),
                    429 => new StudioException(503, "The studio system is busy, try again shortly.", ex),
                    404 => new StudioException(404, message, ex),
                    409 => new StudioException(409, message, ex),
                    >= 400 and < 500 => new StudioException(422, message, ex),
                    _ => new StudioException(502, "The studio system failed to answer.", ex),
                };
            case SdkTimeoutException:
                return new StudioException(504, "The studio system did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or unusable.");
                return new StudioException(502, "The studio system is not configured correctly.", ex);
            case OperationCanceledException:
                return new StudioException(504, "The studio system did not answer in time.", ex);
            default:
                return ex;
        }
    }

    public static (string? Code, string Message) ReadError(ApiException ex)
    {
        string? body = (ex as ApiException<RawError>)?.Error.ReadAsString();
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    var msg = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    var code = err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(msg)) return (code, msg!);
                }
            }
            catch (JsonException) { /* not JSON: fall through */ }
        }
        return (null, string.Create(CultureInfo.InvariantCulture, $"The studio system refused the request (HTTP {(int)ex.StatusCode})."));
    }
}
