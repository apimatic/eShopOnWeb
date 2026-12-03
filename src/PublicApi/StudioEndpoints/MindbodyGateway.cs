using System;
using System.Net.Http;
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
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out the request; <see cref="Status"/> is the HTTP answer.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string message, Exception? inner = null) : base(message, inner) { Status = status; }
}

/// <summary>No usable answer from Mindbody (timeout, connection): a write may or may not have landed.</summary>
public sealed class StudioTransportException : StudioException
{
    public StudioTransportException(string message, Exception inner) : base(503, message, inner) { }
}

/// <summary>Keeps one staff user token for all Mindbody calls and refreshes it before it expires.</summary>
public sealed class StaffTokenProvider
{
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_token != null && _expires - now > TimeSpan.FromMinutes(10))
                return _token;

            if (_token != null && _expires > now && _renewals < 7 && await TryRenewAsync(ct))
                return _token!;

            await IssueAsync(ct);
            return _token!;
        }
        finally { _gate.Release(); }
    }

    public async Task InvalidateAsync(string token, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { if (_token == token) _token = null; }
        finally { _gate.Release(); }
    }

    private async Task<bool> TryRenewAsync(CancellationToken ct)
    {
        try
        {
            var res = await _client.UserToken.RenewToken(new RenewTokenRequest { SiteId = _settings.SiteId!, Authorization = _token! }, cancellationToken: ct);
            if (res.TryGetValue("Expires", out var e) && e.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(e.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var exp))
            {
                _expires = exp;
                _renewals++;
                return true;
            }
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Mindbody token renewal failed ({Type}); issuing a new token.", ex.GetType().Name);
        }
        return false;
    }

    private async Task IssueAsync(CancellationToken ct)
    {
        IssueResponse res;
        try
        {
            res = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
            }, cancellationToken: ct);
        }
        catch (ApiException ex)
        {
            _logger.LogError("Mindbody refused to issue the staff token (HTTP {Status}).", (int)ex.StatusCode);
            throw new StudioException(502, "The studio service is not available right now.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("Mindbody credentials are not usable: {Type}", ex.GetType().Name);
            throw new StudioException(502, "The studio service is not available right now.", ex);
        }
        catch (SdkException ex)
        {
            throw new StudioTransportException("The studio service did not answer.", ex);
        }
        if (string.IsNullOrWhiteSpace(res.AccessToken))
            throw new StudioException(502, "The studio service is not available right now.");
        _token = res.AccessToken;
        _expires = res.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
        _renewals = 0;
    }
}

/// <summary>Front of the SDK: supplies the staff token, retries once on a rejected token, translates failures.</summary>
public sealed class MindbodyGateway
{
    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    /// <summary>Writes are never resent by the SDK; the app owns retry through claims and re-reads.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId!;
        _logger = logger;
    }

    /// <summary>Runs one SDK call with the staff token. <paramref name="isRead"/> calls are re-sent once after a rejected token.</summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct, bool isRead = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (isRead && attempt == 0 && (int)ex.StatusCode is 401 or 403)
            {
                // A rejected token on a read: drop it and try once with a fresh one.
                await _tokens.InvalidateAsync(token, ct);
            }
            catch (ResponseDeserializationException ex) when (!isRead && (int)ex.StatusCode is >= 200 and < 300)
            {
                // The write was answered with success but its body could not be read: it landed, we just cannot
                // see the result. Same as a lost connection: the caller settles it by re-reading.
                _logger.LogWarning("Mindbody accepted a write but its body could not be read ({Path}).", ex.RequestUri?.AbsolutePath);
                throw new StudioTransportException("The studio confirmed the request but its answer could not be read.", ex);
            }
            catch (ApiException ex) { throw Translate(ex); }
            catch (SdkTimeoutException ex) { throw new StudioTransportException("The studio service did not answer in time.", ex); }
            catch (SdkConnectionException ex) { throw new StudioTransportException("The studio service could not be reached.", ex); }
            catch (AuthSchemeException ex)
            {
                _logger.LogError("Mindbody API key is not usable: {Type}", ex.GetType().Name);
                throw new StudioException(502, "The studio service is not available right now.", ex);
            }
        }
    }

    private StudioException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        string? reason = null;
        string? code = null;
        if (ex is ApiException<RawError> raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    if (e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String) reason = m.GetString();
                    if (e.TryGetProperty("Code", out var c)) code = c.ToString();
                }
            }
            catch (Exception) { /* not JSON: keep the generic reason */ }
        }
        _logger.LogWarning("Mindbody answered HTTP {Status} (code {Code}) for {Method} {Path}.", status, code, ex.Method, ex.RequestUri?.AbsolutePath);

        // Our credentials / our quota: not the caller's fault.
        if (status is 401 or 403) return new StudioException(502, "The studio service is not available right now.", ex);
        if (status == 429) return new StudioException(503, "The studio service is busy; try again shortly.", ex);
        if (status >= 500 || status < 400)
            return new StudioException(503, "The studio service failed to process the request.", ex);
        var text = string.IsNullOrWhiteSpace(reason) ? $"The studio refused the request (HTTP {status})." : reason!;
        return status switch
        {
            404 => new StudioException(404, text, ex),
            400 => new StudioException(409, text, ex),
            _ => new StudioException(status, text, ex),
        };
    }
}
