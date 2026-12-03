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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: owns the staff user token (issued on demand, cached until shortly
/// before it expires, re-issued after a 401/403) and turns every SDK failure into a StudioException.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(5);

    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options,
        ILogger<MindbodyGateway> logger, TimeProvider? time = null)
    {
        Client = client;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public MindbodyPublicApiClient Client { get; }

    public string SiteId => _options.CurrentValue.SiteId;

    private async Task<string> GetTokenAsync(bool forceNew, string? staleToken, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token != null && now < _tokenExpires - TokenMargin && !(forceNew && _token == staleToken))
            {
                return _token;
            }

            var o = _options.CurrentValue;
            try
            {
                var response = await Client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = o.SiteId,
                    Body = new IssueRequest { Username = o.Username, Password = o.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                {
                    throw new StudioException(HttpStatusCode.BadGateway, "The studio did not issue an access token.");
                }

                _token = response.AccessToken;
                // A token lives 24 hours; if the expiry is missing assume a short life rather than a long one.
                _tokenExpires = response.Expires ?? now.AddHours(1);
                _logger.LogInformation("Issued a studio staff token valid until {Expires}", _tokenExpires);
                return _token;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
            {
                _token = null;
                throw Translate(ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Runs one SDK call with the staff token. If the studio refuses the token (401/403) it is re-issued once.
    /// </summary>
    public async Task<T> SendAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(false, null, ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Studio refused the staff token with {Status}; issuing a new one", (int)ex.StatusCode);
            var fresh = await GetTokenAsync(true, token, ct);
            try
            {
                return await call(fresh);
            }
            catch (Exception ex2) when (ex2 is not OperationCanceledException and not StudioException)
            {
                throw Translate(ex2);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
        {
            throw Translate(ex);
        }
    }

    public static StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
            {
                var status = api.StatusCode;
                var detail = ex is ApiException<RawError> raw ? ReadMessage(raw.Error) : null;
                var code = (int)status;
                // Our credentials or quota are the problem, not the caller's request.
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new StudioException(HttpStatusCode.BadGateway,
                        "The studio refused this application's access." + (detail == null ? "" : " " + detail), ex);
                }
                if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
                {
                    return new StudioException(HttpStatusCode.ServiceUnavailable,
                        "The studio is busy, try again shortly.", ex);
                }
                if (code is >= 200 and < 300)
                {
                    // success status but an unreadable body: the write may have happened
                    return new StudioException(HttpStatusCode.BadGateway,
                        "The studio's answer could not be read.", ex, outcomeUnknown: true);
                }
                if (code is >= 400 and < 500)
                {
                    var mapped = status is HttpStatusCode.NotFound or HttpStatusCode.Conflict
                        or HttpStatusCode.UnprocessableEntity ? status : HttpStatusCode.BadRequest;
                    return new StudioException(mapped, detail ?? "The studio rejected the request.", ex);
                }
                return new StudioException(HttpStatusCode.BadGateway, "The studio is unavailable.", ex);
            }
            case SdkTimeoutException:
                return new StudioException(HttpStatusCode.ServiceUnavailable,
                    "The studio did not answer in time.", ex, outcomeUnknown: true);
            case SdkConnectionException:
                return new StudioException(HttpStatusCode.ServiceUnavailable,
                    "The studio could not be reached.", ex, outcomeUnknown: true);
            case AuthSchemeException:
                return new StudioException(HttpStatusCode.BadGateway,
                    "The studio credentials are not usable.", ex);
            default:
                return new StudioException(HttpStatusCode.BadGateway, "The studio request failed.", ex);
        }
    }

    private static string? ReadMessage(RawError error)
    {
        try
        {
            var text = error.ReadAsString();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var e)
                && e.ValueKind == JsonValueKind.Object
                && e.TryGetProperty("Message", out var m)
                && m.ValueKind == JsonValueKind.String)
            {
                return m.GetString();
            }
        }
        catch (Exception)
        {
            // not JSON: no usable detail
        }
        return null;
    }
}
