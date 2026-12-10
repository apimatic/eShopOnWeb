using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place that talks to the Mindbody SDK client: it owns the staff token (issued from the configured
/// login, cached until shortly before it expires, re-issued on demand), the time budget of a call, and the
/// translation of SDK failures into <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TokenSkew = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FallbackTokenLifetime = TimeSpan.FromMinutes(10);

    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private volatile string? _token;
    private DateTimeOffset _tokenExpiresAt;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId;

    /// <summary>Per-call options that put the site id on calls whose request record has no site member.</summary>
    public RequestOptions SiteHeader => new() { Headers = new[] { new HeaderParam("siteId", _settings.SiteId) } };

    /// <summary>A token that bounds one request end to end (the caller going away also cancels it).</summary>
    public static CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    /// <summary>Runs a read and translates failures.</summary>
    public async Task<T> Call<T>(Func<string, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        try
        {
            return await CallRaw(operation, ct);
        }
        catch (OperationCanceledException)
        {
            throw new StudioException(503, "The request took too long. Please try again.");
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// Runs a write. If the connection fails after the studio may have acted, the outcome is settled with
    /// <paramref name="settle"/> (a re-read by the reference we sent) before anything is reported.
    /// </summary>
    public async Task<T> Write<T>(
        Func<string, CancellationToken, Task<T>> write,
        Func<CancellationToken, Task<T?>> settle,
        CancellationToken ct) where T : class
    {
        Exception unknown;
        try
        {
            return await CallRaw(write, ct);
        }
        catch (SdkConnectionException ex)
        {
            // SdkTimeoutException derives from SdkConnectionException.
            unknown = ex;
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            // The studio accepted the write but its answer could not be read: the outcome is unknown, not a failure.
            unknown = ex;
        }
        catch (OperationCanceledException ex)
        {
            // The request budget ran out (or the caller left) while the write was in flight.
            unknown = ex;
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex);
        }

        _logger.LogWarning("Write outcome unknown ({Kind}); re-reading studio state.", unknown.GetType().Name);
        using var settleCts = new CancellationTokenSource(SettleBudget);
        T? found = null;
        try
        {
            found = await settle(settleCts.Token);
        }
        catch (Exception settleEx)
        {
            _logger.LogWarning(settleEx, "Re-read after an unknown write outcome failed.");
        }

        if (found is not null)
        {
            return found;
        }

        throw new StudioException(503, "The studio did not confirm the request. Please try again.", unknown) { OutcomeUnknown = true };
    }

    private async Task<T> CallRaw<T>(Func<string, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await operation(token, ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            // The token may have been revoked or expired early: issue a fresh one and replay once. A 401 means the
            // studio did not process the call, so replaying a write is safe.
            _logger.LogInformation("Studio token rejected (401); issuing a new one.");
            Invalidate(token);
            token = await GetTokenAsync(ct);
            return await operation(token, ct);
        }
    }

    private void Invalidate(string rejected)
    {
        if (_token == rejected)
        {
            _token = null;
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var cached = _token;
        if (cached is not null && _time.GetUtcNow() < _tokenExpiresAt)
        {
            return cached;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            cached = _token;
            if (cached is not null && _time.GetUtcNow() < _tokenExpiresAt)
            {
                return cached;
            }

            var response = await Client.UserToken.IssueToken(new()
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new StudioException(502, "The studio service did not issue an access token.");
            }

            var now = _time.GetUtcNow();
            var expires = response.Expires ?? now + FallbackTokenLifetime;
            var effective = expires - TokenSkew;
            _tokenExpiresAt = effective > now ? effective : now + TimeSpan.FromSeconds(30);
            _token = response.AccessToken;
            _logger.LogInformation("Studio staff token issued.");
            return response.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
            {
                var (code, message) = ReadError(api.Error);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Studio refused a call: HTTP {Status}, code {Code}.", status, code);
                if (status is 401 or 403)
                {
                    // Our credentials or permissions, not something the caller can fix.
                    return new StudioException(502, "The studio service refused the request" +
                        (string.IsNullOrEmpty(message) ? "." : $": {message}"), ex);
                }

                if (status is 429 or >= 500)
                {
                    return new StudioException(503, "The studio service is unavailable. Please try again.", ex);
                }

                var reason = string.IsNullOrEmpty(message) ? "The studio refused the request." : message;
                return new StudioException(status == 404 ? 404 : 422, reason, ex);
            }
            case ApiException api:
                _logger.LogError(ex, "Studio response could not be read (HTTP {Status}).", (int)api.StatusCode);
                return new StudioException(502, "The studio service returned a response that could not be processed.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Studio service unreachable or timed out.");
                return new StudioException(503, "The studio service did not answer. Please try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials missing or rejected.");
                return new StudioException(502, "The studio service credentials are not accepted.", ex);
            case SdkException:
                _logger.LogError(ex, "Studio call failed.");
                return new StudioException(502, "The studio service call failed.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio service.");
                return new StudioException(500, "Unexpected error.", ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }
}
