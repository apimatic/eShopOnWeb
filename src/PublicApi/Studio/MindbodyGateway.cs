using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place Mindbody SDK calls go through: staff-token lifecycle, the per-request time budget,
/// and the translation of every SDK failure into a caller-safe <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Total time one HTTP request of ours may spend on Mindbody (all its calls together).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(60);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    /// <summary>A token that cancels when the caller goes away or the Mindbody budget for this request is spent.</summary>
    public CancellationTokenSource NewBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task<string> GetTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (!forceRefresh && _token is not null && _tokenExpires - now > RefreshBefore)
            return _token;

        await _tokenLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (!forceRefresh && _token is not null && _tokenExpires - now > RefreshBefore)
                return _token;

            var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new InvalidOperationException("Mindbody returned no access token.");
            _token = response.AccessToken;
            _tokenExpires = response.Expires ?? now.AddHours(24);
            _logger.LogInformation("Mindbody staff token issued; expires {Expires}", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public Task<T> ReadAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct, bool needsStaffToken = true) =>
        RunAsync(call, isWrite: false, ct, needsStaffToken);

    /// <summary>A write: SDK retries are off (callers pass WriteOptions); an ambiguous failure throws StudioOutcomeUnknownException.</summary>
    public Task<T> WriteAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct, bool needsStaffToken = true) =>
        RunAsync(call, isWrite: true, ct, needsStaffToken);

    public static RequestOptions WriteOptions { get; } = new() { MaxRetries = 0 };

    /// <summary>Consumer mode: no Authorization header at all (a null value removes the empty default one).</summary>
    public static RequestOptions NoAuthorization { get; } =
        new() { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)] };

    /// <summary>Consumer mode and no SDK resend of the write.</summary>
    public static RequestOptions NoAuthorizationWrite { get; } =
        new() { MaxRetries = 0, Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)] };

    private async Task<T> RunAsync<T>(Func<string, CancellationToken, Task<T>> call, bool isWrite, CancellationToken ct, bool needsStaffToken)
    {
        try
        {
            if (!needsStaffToken) return await call("", ct);
            string token;
            try { token = await GetTokenAsync(false, ct); }
            catch (Exception ex) when (ex is SdkException or InvalidOperationException) { throw TokenFailure(ex); }

            try
            {
                return await call(token, ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Expired / revoked staff token: Mindbody refused before acting. Re-issue once and resend.
                _logger.LogWarning("Mindbody rejected the staff token ({Status}); re-issuing once", (int)ex.StatusCode);
                try { token = await GetTokenAsync(true, ct); }
                catch (Exception ex2) when (ex2 is SdkException or InvalidOperationException) { throw TokenFailure(ex2); }
                return await call(token, ct);
            }
        }
        catch (StudioException) { throw; }
        catch (StudioOutcomeUnknownException) { throw; }
        catch (ApiException<RawError> ex) when (isWrite && (int)ex.StatusCode >= 500 && (int)ex.StatusCode != 503)
        {
            _logger.LogWarning("Mindbody write answered HTTP {Status}: outcome unknown", (int)ex.StatusCode);
            throw new StudioOutcomeUnknownException(ex);
        }
        catch (ApiException<RawError> ex) { throw Refusal(ex, ex.Error); }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Mindbody returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            if (isWrite && (int)ex.StatusCode is >= 200 and < 300) throw new StudioOutcomeUnknownException(ex);
            throw new StudioException(502, "The studio system returned a response that could not be processed.", inner: ex);
        }
        catch (ApiException ex) { throw Refusal(ex, null); }
        catch (SdkTimeoutException ex)
        {
            if (isWrite) throw new StudioOutcomeUnknownException(ex);
            throw new StudioException(503, "The studio system did not answer in time.", inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            if (isWrite) throw new StudioOutcomeUnknownException(ex);
            throw new StudioException(503, "The studio system is unreachable.", inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody API credentials are not usable");
            throw new StudioException(503, "The studio system is not available.", inner: ex);
        }
        catch (OperationCanceledException ex)
        {
            // Budget elapsed (a caller that aborted never sees this response).
            if (isWrite) throw new StudioOutcomeUnknownException(ex);
            throw new StudioException(503, "The studio system did not answer in time.", inner: ex);
        }
    }

    private StudioException TokenFailure(Exception ex)
    {
        _logger.LogError(ex, "Mindbody staff token could not be issued");
        return new StudioException(503, "The studio system is not available.", inner: ex);
    }

    private static ApiErrorModel? ReadError(RawError? raw)
    {
        if (raw is null) return null;
        try { return raw.ReadAsJson<ApiErrorResponseModel>()?.Error; }
        catch (Exception) { return null; }
    }

    private StudioException Refusal(ApiException ex, RawError? raw)
    {
        var status = (int)ex.StatusCode;
        var err = ReadError(raw);
        _logger.LogWarning("Mindbody refused: HTTP {Status} code {Code} reason {Reason}", status, err?.Code, err?.ReasonCode);
        if (status is 401 or 403 or 429)
            return new StudioException(503, "The studio system is not available.", err?.Code, inner: ex);
        if (status >= 500 || status < 400)
            return new StudioException(502, "The studio system failed to process the request.", err?.Code, inner: ex);
        var message = string.IsNullOrWhiteSpace(err?.Message) ? "The studio system refused the request." : err!.Message!;
        var mapped = err?.Code == "PaymentRequired" ? 402 : status switch { 404 => 404, 409 => 409, _ => 422 };
        return new StudioException(mapped, message, err?.Code, providerRefusal: true, inner: ex);
    }
}
