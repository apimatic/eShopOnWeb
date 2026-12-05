using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one door to Mindbody: owns the singleton SDK client, the staff token (re-issued before it
/// expires, so the app can run for weeks), the per-request total budget, and the translation of every
/// SDK failure into <see cref="MindbodyRefusalException"/> / <see cref="MindbodyUnavailableException"/>.
/// </summary>
public sealed class MindbodyGateway : IDisposable
{
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(30);

    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private volatile string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyPublicApiClient Client { get; }
    public MindbodySettings Settings { get; }
    public string SiteId => Settings.SiteId;

    public MindbodyGateway(MindbodySettings settings, MindbodyPublicApiClient client, ILogger<MindbodyGateway> logger)
    {
        Settings = settings;
        Client = client;
        _logger = logger;
    }

    /// <summary>Options for a write: the SDK must not resend it (the app owns every resend).</summary>
    public static RequestOptions WriteOptions { get; } = new() { MaxRetries = 0 };

    /// <summary>
    /// Runs <paramref name="call"/> with the staff token inside the total budget. A 401 (token refused,
    /// nothing processed) drops the token and retries once with a new one.
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct,
        TimeSpan? budget = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget ?? TimeSpan.FromSeconds(Settings.TotalBudgetSeconds));
        var refreshed = false;
        while (true)
        {
            try
            {
                var token = await GetTokenAsync(cts.Token);
                return await call(token, cts.Token);
            }
            catch (Exception ex) when (ex is not (MindbodyRefusalException or MindbodyUnavailableException))
            {
                var translated = Translate(ex, ct);
                if (translated is null) throw; // the caller's own cancellation / not ours
                if (translated is MindbodyRefusalException { StatusCode: 401 } && !refreshed)
                {
                    refreshed = true;
                    _token = null;
                    continue;
                }
                throw translated;
            }
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _tokenExpires - DateTimeOffset.UtcNow > TokenRefreshMargin) return token;

        await _tokenLock.WaitAsync(ct);
        try
        {
            token = _token;
            if (token != null && _tokenExpires - DateTimeOffset.UtcNow > TokenRefreshMargin) return token;

            var response = await Client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = Settings.SiteId,
                Body = new IssueRequest { Username = Settings.Username, Password = Settings.Password }
            }, WriteOptions, ct);
            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new MindbodyUnavailableException("Mindbody issued no staff token.");
            }
            _tokenExpires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _token = response.AccessToken;
            _logger.LogInformation("Mindbody staff token issued, expires {Expires}", _tokenExpires);
            return response.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>Returns null for the caller's own cancellation (rethrown as is).</summary>
    private Exception? Translate(Exception ex, CancellationToken callerToken)
    {
        switch (ex)
        {
            case OperationCanceledException when callerToken.IsCancellationRequested:
                return null;
            case OperationCanceledException:
                return new MindbodyUnavailableException("Mindbody did not answer within the time budget.", ex);
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, SafeRead(api.Error), ex);
            case ApiException api2:
                // includes ResponseDeserializationException: the server answered, the body did not match
                return FromStatus(api2.StatusCode, null, ex);
            case SdkTimeoutException:
                return new MindbodyUnavailableException("Mindbody did not answer in time.", ex);
            case SdkConnectionException:
                return new MindbodyUnavailableException("Mindbody could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or were not applied");
                return new MindbodyUnavailableException("The studio service is not available.", ex);
            case SdkException:
                return new MindbodyUnavailableException("The Mindbody call failed.", ex);
            default:
                return null;
        }
    }

    private static string? SafeRead(RawError error)
    {
        try { return error.ReadAsString(); }
        catch (Exception) { return null; }
    }

    private Exception FromStatus(HttpStatusCode status, string? body, Exception inner)
    {
        var code = "";
        var message = "";
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    if (err.TryGetProperty("Code", out var c)) code = c.ToString();
                    if (err.TryGetProperty("Message", out var m)) message = m.ToString();
                }
            }
            catch (JsonException)
            {
                // not JSON (gateway/proxy page): keep the status only
            }
        }
        var numeric = (int)status;
        _logger.LogWarning("Mindbody answered {Status} code={Code} message={Message}", numeric, code, message);
        if (numeric is >= 400 and < 500 && numeric is not (408 or 425 or 429))
        {
            return new MindbodyRefusalException(numeric, code,
                string.IsNullOrWhiteSpace(message) ? $"Mindbody refused the request ({numeric})." : message);
        }
        return new MindbodyUnavailableException($"Mindbody answered {numeric}.", inner);
    }

    public void Dispose() => _tokenLock.Dispose();
}
