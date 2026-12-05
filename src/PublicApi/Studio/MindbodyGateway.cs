using System;
using System.Collections.Generic;
using System.Net;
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
/// The one place that fronts the Mindbody SDK: staff token lifecycle, the call budget,
/// and translation of SDK failures into the status the caller sees.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Whole-call budget for one inbound request.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(50);
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(10);

    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _options = options;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    public string SiteId => _options.CurrentValue.SiteId;

    /// <summary>Writes are never resent by the SDK: the app owns the resend through its claims.</summary>
    public static RequestOptions NoRetry { get; } = new() { MaxRetries = 0 };

    /// <summary>Runs a call under the whole-request budget, linked to the caller's cancellation.</summary>
    public async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw StudioException.Unavailable("The studio did not answer in time. Try again.");
        }
    }

    /// <summary>
    /// Runs a call that needs the staff token. A rejected token (401/403) is dropped and reissued once.
    /// </summary>
    public async Task<T> WithStaffToken<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(null, ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Mindbody rejected the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
            token = await GetTokenAsync(token, ct);
            return await call(token);
        }
    }

    private async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        if (rejected is null && TokenValid()) return _token!;
        await _tokenLock.WaitAsync(ct);
        try
        {
            // Single flight: whoever got the lock first already refreshed it.
            if (TokenValid() && _token != rejected) return _token!;
            var o = _options.CurrentValue;
            try
            {
                var response = await Client.UserToken.IssueToken(
                    new IssueTokenRequest
                    {
                        SiteId = o.SiteId,
                        Body = new IssueRequest { Username = o.Username, Password = o.Password },
                    },
                    NoRetry,
                    ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw StudioException.Unavailable("The studio did not issue a staff token.");
                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
                return _token;
            }
            catch (ApiException<MindbodyPublicApi.Errors.IssueTokenError> ex)
            {
                _logger.LogError("Mindbody IssueToken failed with status {Status}; check the Mindbody credentials", (int)ex.StatusCode);
                throw new StudioException(HttpStatusCode.BadGateway, "The studio rejected the app's staff login.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private bool TokenValid() => _token is not null && _tokenExpires - DateTimeOffset.UtcNow > TokenRefreshMargin;

    /// <summary>Reads the provider's own reason from an error body.</summary>
    public static string ReasonOf(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                var model = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                var msg = model?.Error?.Message;
                if (!string.IsNullOrWhiteSpace(msg)) return msg!;
            }
        }
        catch (Exception)
        {
            // the body was not the documented shape: fall back to the status
        }

        return $"The studio refused the request ({(int)ex.StatusCode}).";
    }

    /// <summary>
    /// The one mapping of an SDK failure onto the status the caller sees: a refusal of the caller's own
    /// request keeps a 4xx with the studio's reason; our credentials, quota, outages and unknowns are 5xx.
    /// </summary>
    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException se:
                return se;
            case ResponseDeserializationException rd:
                _logger.LogWarning("Mindbody answered {Status} with an unreadable body", (int)rd.StatusCode);
                return new StudioException(HttpStatusCode.BadGateway, "The studio sent an answer that could not be read.", ex);
            case ApiException api:
                var reason = ReasonOf(api);
                _logger.LogWarning("Mindbody refused {Method} with {Status}: {Reason}", api.Method, (int)api.StatusCode, reason);
                var code = (int)api.StatusCode;
                if (api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new StudioException(HttpStatusCode.BadGateway, "The studio did not accept the app's credentials: " + reason, ex);
                if (api.StatusCode == HttpStatusCode.TooManyRequests)
                    return StudioException.Unavailable("The studio is busy. Try again shortly.", ex);
                if (code >= 500)
                    return StudioException.Unavailable("The studio is temporarily unavailable. Try again.", ex);
                if (api.StatusCode == HttpStatusCode.NotFound) return StudioException.NotFound(reason);
                if (api.StatusCode == HttpStatusCode.Conflict) return StudioException.Conflict(reason);
                return StudioException.BadRequest(reason);
            case SdkTimeoutException:
                return StudioException.Unavailable("The studio did not answer in time. Try again.", ex);
            case SdkConnectionException:
                return StudioException.Unavailable("The studio could not be reached. Try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or could not be applied");
                return new StudioException(HttpStatusCode.BadGateway, "The studio integration is not configured correctly.", ex);
            default:
                throw new InvalidOperationException("Unexpected studio failure", ex);
        }
    }

    /// <summary>True when the failure means the write may or may not have reached the studio.</summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException or ResponseDeserializationException
        || (ex is ApiException api && (int)api.StatusCode >= 500);

    /// <summary>True when the failure is a definite refusal (the studio did not act).</summary>
    public static bool IsRefusal(Exception ex) => ex is ApiException && !IsUnknownOutcome(ex);

    /// <summary>Walks a limit/offset list to the end; reports whether the page cap cut it short.</summary>
    public static async Task<(List<T> Items, bool Complete)> WalkAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page,
        int pageSize = 200,
        int maxPages = 25)
    {
        var all = new List<T>();
        var offset = 0;
        for (var i = 0; i < maxPages; i++)
        {
            var (items, total) = await page(pageSize, offset);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += count;
            if (count == 0) return (all, true);
            if (total is not null ? offset >= total : count < pageSize) return (all, true);
        }

        return (all, false);
    }
}
