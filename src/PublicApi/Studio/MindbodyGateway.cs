using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls Mindbody: holds the staff token (re-issued before it expires, so the app can run
/// for weeks), bounds a whole inbound request with one budget, and turns every SDK failure into a
/// <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(10);

    private readonly StudioSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<StudioSettings> settings, TimeProvider time,
        ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId!;
    public StudioSettings Settings => _settings;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>
    /// Runs the call with a staff token under one request budget. A 401 (token revoked or expired early)
    /// drops the token and retries once: Mindbody did not act on a 401.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var token = await GetTokenAsync(cts.Token);
                try
                {
                    return await call(token, cts.Token);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    _logger.LogWarning("Mindbody answered 401; re-issuing the staff token");
                    await InvalidateAsync(token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioOutcomeUnknownException("The studio did not answer in time.");
        }
        catch (Exception ex) when (ex is SdkException or JsonException)
        {
            throw Translate(ex);
        }
    }

    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api, api.Error.ReadAsString());
            case ResponseDeserializationException rde:
                if ((int)rde.StatusCode is >= 200 and < 300)
                    return new StudioOutcomeUnknownException("The studio answered with a response that could not be read.", ex);
                return FromStatus(rde, null);
            case ApiException api:
                return FromStatus(api, null);
            case SdkTimeoutException:
                return new StudioOutcomeUnknownException("The studio did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioOutcomeUnknownException("The studio could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are not usable");
                return new StudioException(502, "The studio is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio is unavailable.", ex);
        }
    }

    private StudioException FromStatus(ApiException api, string? body)
    {
        var status = (int)api.StatusCode;
        var (code, message) = ReadError(body);
        _logger.LogWarning("Mindbody answered {Status} {Code} {Message}", status, code, message);
        // Our credentials / our quota: the caller did nothing wrong.
        if (status is 401 or 403) return new StudioException(502, "The studio is unavailable.", api);
        if (status is 429 or 503) return new StudioException(503, "The studio is busy, try again shortly.", api);
        if (status is >= 400 and < 500)
        {
            var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
            return new StudioException(status == 404 ? 404 : status == 409 ? 409 : 422, reason, api);
        }
        return new StudioException(502, "The studio is unavailable.", api);
    }

    private static (string? Code, string? Message) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("Code", out var c) ? c.ToString() : null;
                var msg = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _time.GetUtcNow() < _tokenExpires - TokenMargin) return token;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _tokenExpires - TokenMargin) return _token;
            MindbodyPublicApi.Models.IssueResponse issued;
            try
            {
                issued = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new MindbodyPublicApi.Models.IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);
            }
            catch (ApiException ex)
            {
                // Our own credentials were refused or the answer was unreadable: not the caller's doing.
                _logger.LogError(ex, "Could not issue a Mindbody staff token ({Status})", (int)ex.StatusCode);
                throw new StudioException(502, "The studio is unavailable.", ex);
            }
            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new StudioException(502, "The studio is unavailable.");
            _token = issued.AccessToken;
            _tokenExpires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task InvalidateAsync(string usedToken)
    {
        await _tokenLock.WaitAsync();
        try { if (_token == usedToken) _token = null; }
        finally { _tokenLock.Release(); }
    }
}
