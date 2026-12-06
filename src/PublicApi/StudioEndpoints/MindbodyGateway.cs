using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: it owns the SDK client, the staff user token, the total time
/// budget of a request and the translation of SDK failures into <see cref="StudioException"/>s.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Total time a caller waits for one of our requests (it spans every SDK call a handler makes).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        Time = time;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public TimeProvider Time { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>Runs a handler's work inside the total budget, also stopping when the caller disconnects.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MindbodyUnreachableException("The studio did not answer in time; please try again.");
        }
    }

    /// <summary>Reads from Mindbody with the staff token (the SDK may retry a read once).</summary>
    public Task<T> ReadAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct) =>
        SendAsync(call, null, ct);

    /// <summary>Writes to Mindbody with the staff token; the SDK never resends a write, the application owns that.</summary>
    public Task<T> WriteAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct) =>
        SendAsync(call, WriteOptions, ct);

    private async Task<T> SendAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, RequestOptions? options, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await Translate(() => call(token, options, ct));
        }
        catch (MindbodyRefusalException ex) when (ex.ProviderStatus == 401)
        {
            // A 401 means the provider did nothing, so one resend with a fresh token is safe even for a write.
            _logger.LogWarning("Mindbody rejected the staff token; issuing a new one.");
            await InvalidateAsync(token, ct);
            token = await GetTokenAsync(ct);
            return await Translate(() => call(token, options, ct));
        }
    }

    private async Task InvalidateAsync(string rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token == rejected) _token = null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (TokenValid()) return _token!;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (TokenValid()) return _token!;
            var s = _settings.CurrentValue;
            var response = await Translate(() => Client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, WriteOptions, ct));
            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new MindbodyRefusalException(403, null, "no user token was issued");
            _token = response.AccessToken;
            // Without a usable expiry assume the documented 24 h lifetime.
            _tokenExpires = response.Expires ?? Time.GetUtcNow().AddHours(24);
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires}.", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private bool TokenValid() => _token is not null && _tokenExpires - Time.GetUtcNow() > TokenRefreshMargin;

    /// <summary>The one ladder that turns SDK failures into the application's own exception types.</summary>
    private async Task<T> Translate<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _logger.LogError("Mindbody refused to issue a staff token (HTTP {Status}).", (int)ex.StatusCode);
            string? message = null;
            ex.Error.Match(
                onApiErrorResponseModel: m => message = m.Error?.Message,
                otherwise: _ => { });
            // Bad studio credentials are an operations fault, not the caller's.
            throw new MindbodyRefusalException(403, null, message ?? "the studio credentials were refused", ex);
        }
        catch (ApiException<RawError> ex)
        {
            string? code = null, message = null;
            try
            {
                var body = ex.Error.ReadAsJson<ApiErrorResponseModel>();
                code = body?.Error?.Code;
                message = body?.Error?.Message;
            }
            catch (Exception)
            {
                // Not JSON (a proxy page): the status alone is what we have.
            }
            _logger.LogWarning("Mindbody answered HTTP {Status}, code {Code} for {Method} {Uri}.",
                (int)ex.StatusCode, code, ex.Method, ex.RequestUri);
            throw new MindbodyRefusalException((int)ex.StatusCode, code, message, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Mindbody returned a body that could not be read (HTTP {Status}).", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new MindbodyUnreachableException("The studio's answer could not be read.", ex);
            throw new MindbodyRefusalException((int)ex.StatusCode, null, null, ex);
        }
        catch (SdkConnectionException ex)   // includes SdkTimeoutException
        {
            _logger.LogWarning("Mindbody did not answer: {Reason}", ex.GetType().Name);
            throw new MindbodyUnreachableException("The studio did not answer; please try again.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "The Mindbody API credential could not be applied.");
            throw new MindbodyRefusalException(403, null, "the studio credentials are not usable", ex);
        }
    }
}
