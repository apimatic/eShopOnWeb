using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one boundary in front of the Mindbody SDK: the staff user token (kept fresh for a weeks-long run), the
/// site time zone, the per-call budget and the translation of every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;

    private readonly object _tokenLock = new();
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private Task<string>? _issuing;

    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId!;
    public DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>Runs the work under one total budget. A write is not tied to the caller's abort token.</summary>
    public async Task<T> Bounded<T>(bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new ProviderException(504, "The studio system did not answer in time.");
        }
    }

    /// <summary>
    /// Calls the SDK with the staff token. A write turns the SDK's own resends off: the app owns repeats.
    /// A rejected token is discarded and re-issued once.
    /// </summary>
    public async Task<T> Call<T>(bool write, CancellationToken ct, Func<string, RequestOptions?, CancellationToken, Task<T>> op)
    {
        var retried = false;
        while (true)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await op(token, write ? NoRetry : null, ct);
            }
            catch (ApiException ex) when (!retried && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
            {
                retried = true;
                InvalidateToken(token);
                _logger.LogWarning("Mindbody staff token was rejected ({Status}); re-issuing.", (int)ex.StatusCode);
            }
            catch (SdkException ex)
            {
                throw Translate(ex);
            }
        }
    }

    private void InvalidateToken(string rejected)
    {
        lock (_tokenLock)
        {
            if (_token == rejected) _token = null;
        }
    }

    private Task<string> GetTokenAsync(CancellationToken ct)
    {
        Task<string> issuing;
        lock (_tokenLock)
        {
            if (_token is not null && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin)
            {
                return Task.FromResult(_token);
            }

            _issuing ??= IssueAsync();
            issuing = _issuing;
        }

        return issuing.WaitAsync(ct);
    }

    // One shared issue for all concurrent callers; it runs on its own bound, never on a caller's token.
    private async Task<string> IssueAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: cts.Token);

            var token = response.AccessToken;
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new ProviderException(502, "The studio system did not issue an access token.");
            }

            lock (_tokenLock)
            {
                _token = token;
                _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(2);
            }

            return token;
        }
        catch (SdkException ex)
        {
            // IssueToken's 400/403 mean OUR credentials are wrong: never the caller's fault.
            _logger.LogError(ex, "Mindbody staff token could not be issued.");
            var reason = ex is ApiException a && (int)a.StatusCode >= 400 && (int)a.StatusCode < 500
                ? "The studio system rejected the application's credentials."
                : "The studio system is unavailable.";
            throw new ProviderException(502, reason, ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new ProviderException(504, "The studio system did not answer in time.", ex);
        }
        finally
        {
            lock (_tokenLock)
            {
                _issuing = null;
            }
        }
    }

    /// <summary>The site's time zone (cached for an hour: the process lives for weeks).</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is { } cached && _time.GetUtcNow() - _zoneFetched < CacheTtl) return cached;

        // GetSites has no SiteId member on its request record, and a staff token without the siteId header is
        // rejected as a site mismatch: the header is added per call.
        var siteHeader = new RequestOptions { Headers = [new HeaderParam("siteId", _settings.SiteId)] };
        var response = await Call(false, ct, (token, _, c) => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            RequestSiteIds = [int.Parse(_settings.SiteId!)],
            Authorization = token,
        }, siteHeader, c));

        var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
        var zone = FindZone(id);
        if (zone is null)
        {
            _logger.LogError("Mindbody site time zone could not be resolved from '{TimeZone}'.", id);
            throw new ProviderException(502, "The studio's time zone could not be determined.");
        }

        _zone = zone;
        _zoneFetched = _time.GetUtcNow();
        return zone;
    }

    private static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        foreach (var candidate in new[] { id.Trim(), id.Trim().Replace(' ', '_') })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        return null;
    }

    /// <summary>Translates an SDK failure into the app's 4xx/5xx with a reason.</summary>
    public ProviderException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                var (code, message) = ReadProviderError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody answered {Status} {Code}: {Message}", status, code, message);
                var reason = string.IsNullOrWhiteSpace(code) ? message : $"{code}: {message}";
                if (api is ResponseDeserializationException || status >= 500 || status == 401 || status == 403 || status == 429)
                {
                    // our credentials / quota / provider fault: the caller did nothing wrong
                    return new ProviderException(status == 429 ? 503 : 502, "The studio system could not process the request. " + reason, ex);
                }

                return new ProviderException(422, reason, ex);
            case SdkTimeoutException:
                return new ProviderException(504, "The studio system did not answer in time.", ex);
            case SdkConnectionException:
                return new ProviderException(503, "The studio system is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials could not be applied.");
                return new ProviderException(502, "The studio system credentials are not usable.", ex);
            default:
                return new ProviderException(502, "The studio system failed.", ex);
        }
    }

    private static (string? Code, string Message) ReadProviderError(ApiException api)
    {
        string? body = null;
        if (api is ApiException<RawError> raw)
        {
            try { body = raw.Error.ReadAsString(); } catch (Exception) { }
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    if (code is not null || msg is not null) return (code, msg ?? "The studio system refused the request.");
                }
            }
            catch (JsonException) { }
        }

        return (null, $"The studio system refused the request (HTTP {(int)api.StatusCode}).");
    }
}
