using System;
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
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one door to Mindbody: holds the studio staff token (issued from configuration, re-issued before it
/// expires and when Mindbody rejects it), bounds every request with one deadline, and turns every SDK
/// failure into a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Whole-request budget: every Mindbody call a handler makes shares it.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ReadAttemptTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan WriteAttemptTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        TimeProvider clock, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId!;
    public TimeProvider Clock => _clock;

    /// <summary>A request's budget: cancelled when the caller goes away or the deadline passes.</summary>
    public sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        public CancellationToken Caller { get; }
        public CancellationToken Token => _cts.Token;
        public bool CallerGone => Caller.IsCancellationRequested;

        internal Budget(CancellationToken caller)
        {
            Caller = caller;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _cts.CancelAfter(RequestBudget);
        }

        public void Dispose() => _cts.Dispose();
    }

    public Budget NewBudget(CancellationToken caller) => new(caller);

    /// <summary>Per-call options: reads may be resent by the SDK twice, writes once (only where Mindbody says it did nothing).</summary>
    private static RequestOptions OptionsFor(bool write) => new()
    {
        Timeout = write ? WriteAttemptTimeout : ReadAttemptTimeout,
        MaxRetries = write ? 1 : 2,
    };

    public Task<T> ReadAsync<T>(Budget budget, Func<string, RequestOptions, CancellationToken, Task<T>> call) =>
        ExecuteAsync(budget, call, write: false);

    public Task<T> WriteAsync<T>(Budget budget, Func<string, RequestOptions, CancellationToken, Task<T>> call) =>
        ExecuteAsync(budget, call, write: true);

    private async Task<T> ExecuteAsync<T>(Budget budget, Func<string, RequestOptions, CancellationToken, Task<T>> call, bool write)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(budget);
            try
            {
                return await call(token, OptionsFor(write), budget.Token);
            }
            catch (ApiException ex) when (attempt == 0 && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
            {
                // The token was rejected (expired early, revoked): drop it, issue a new one, try once more.
                _logger.LogWarning("Mindbody rejected the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, budget, write);
            }
        }
    }

    private void Invalidate(string rejected)
    {
        if (_token == rejected)
            _token = null;
    }

    private bool TokenFresh(string? current) =>
        current is not null && _tokenExpires - _clock.GetUtcNow() > TokenRefreshMargin;

    private async Task<string> GetTokenAsync(Budget budget)
    {
        var current = _token;
        if (TokenFresh(current))
            return current!;

        try
        {
            await _tokenLock.WaitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!budget.CallerGone)
        {
            throw StudioException.Unavailable("The studio system did not answer in time.");
        }

        try
        {
            current = _token;
            if (TokenFresh(current))
                return current!;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new RequestOptions { Timeout = ReadAttemptTimeout, MaxRetries = 2 }, budget.Token);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw StudioException.Unavailable("The studio system is not available right now.");

            _token = response.AccessToken;
            _tokenExpires = response.Expires ?? _clock.GetUtcNow().AddHours(1);
            _logger.LogInformation("Studio staff token issued, expires {Expires:u}", _tokenExpires);
            return _token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Our own credentials: the caller did nothing wrong, whatever the status.
            if (ex is OperationCanceledException && budget.CallerGone)
                throw;
            _logger.LogError(ex, "Could not issue the Mindbody staff token");
            throw StudioException.Unavailable("The studio system is not available right now.", ex);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>The single place SDK failures become the app's own: distinct kinds, no SDK text on the wire.</summary>
    private Exception Translate(Exception ex, Budget budget, bool write)
    {
        switch (ex)
        {
            case OperationCanceledException when budget.CallerGone:
                return ex; // the client went away: not a provider failure
            case OperationCanceledException:
            case SdkConnectionException: // includes SdkTimeoutException
                _logger.LogWarning(ex, "Mindbody did not answer");
                return write
                    ? new OutcomeUnknownException(ex)
                    : StudioException.Unavailable("The studio system did not answer in time. Please try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are not usable");
                return StudioException.Unavailable("The studio system is not available right now.", ex);
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Mindbody answered with a body that could not be read (status {Status})", (int)rde.StatusCode);
                if ((int)rde.StatusCode is >= 200 and < 300)
                {
                    return write
                        ? new OutcomeUnknownException(ex)
                        : StudioException.Unavailable("The studio system returned an answer that could not be read.", ex);
                }
                return FromStatus((int)rde.StatusCode, null, null, ex);
            case ApiException<RawError> api:
                var (message, code) = ReadBody(api.Error);
                return FromStatus((int)api.StatusCode, message, code, ex);
            case ApiException api2:
                return FromStatus((int)api2.StatusCode, null, null, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return StudioException.Unavailable("The studio system is not available right now.", ex);
        }
    }

    private Exception FromStatus(int status, string? message, string? code, Exception inner)
    {
        _logger.LogWarning("Mindbody answered {Status} code={Code} message={Message}", status, code, message);
        // Our credentials / permissions / quota: not the caller's to fix.
        if (status is 401 or 403)
            return StudioException.Unavailable("The studio system is not available right now.", inner);
        if (status == 429)
            return StudioException.Unavailable("The studio system is busy. Please try again shortly.", inner);
        if (status is >= 400 and < 500)
        {
            var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
            return new StudioException(status == 404 ? 404 : status == 409 ? 409 : 400, reason, inner);
        }
        return StudioException.Unavailable("The studio system is not available right now.", inner);
    }

    private static (string? Message, string? Code) ReadBody(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return (msg, code);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }
}
