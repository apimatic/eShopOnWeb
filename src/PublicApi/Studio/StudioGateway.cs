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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The single door to Mindbody: owns the staff user token (cached and refreshed before it expires, so the
/// process can run for weeks), re-issues it once on a 401, and turns every SDK failure into a
/// <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public class StudioGateway
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public StudioGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StudioGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string SiteId => _settings.SiteId;

    /// <summary>
    /// Calls Mindbody with the staff token (the SDK sends a blank Authorization header otherwise, which is invalid,
    /// so every call carries one); a 401 re-issues the token and repeats the call once.</summary>
    public Task<T> Staff<T>(Func<MindbodyPublicApiClient, string, CancellationToken, Task<T>> call, CancellationToken ct)
        => Run(true, call, ct);

    private async Task<T> Run<T>(bool staff, Func<MindbodyPublicApiClient, string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = string.Empty;
            try
            {
                if (staff)
                {
                    token = await GetTokenAsync(ct);
                }

                return await call(_client, token, ct);
            }
            catch (StudioException)
            {
                throw;
            }
            catch (ApiException ex) when (staff && attempt == 0 && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Mindbody rejected the staff token; issuing a new one.");
                await InvalidateAsync(token);
            }
            catch (Exception ex)
            {
                throw Translate(ex);
            }
        }
    }

    private async Task InvalidateAsync(string rejected)
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (_token == rejected)
            {
                _token = null;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && DateTimeOffset.UtcNow < _tokenExpires - RefreshBefore)
        {
            return current;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires - RefreshBefore)
            {
                return _token;
            }

            var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new MindbodyPublicApi.Models.IssueRequest
                {
                    Username = _settings.Username,
                    Password = _settings.Password,
                },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new StudioException(502, "The studio rejected the staff credentials.");
            }

            _token = response.AccessToken;
            _tokenExpires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            return _token;
        }
        catch (ApiException<MindbodyPublicApi.Errors.IssueTokenError> ex)
        {
            _logger.LogError("Mindbody refused to issue a staff token (HTTP {Status}).", (int)ex.StatusCode);
            throw new StudioException(502, "The studio rejected the staff credentials.", inner: ex);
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
                return FromStatus(api.StatusCode, ReadMessage(api.Error), api);
            case ResponseDeserializationException de:
                if ((int)de.StatusCode is >= 200 and < 300)
                {
                    _logger.LogError(de, "Mindbody returned an unreadable success body.");
                    return new StudioException(502, "The studio returned a response that could not be read.", true, de);
                }

                return FromStatus(de.StatusCode, null, de);
            case ApiException api:
                return FromStatus(api.StatusCode, null, api);
            case SdkTimeoutException:
                return new StudioException(504, "The studio did not answer in time.", true, ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio could not be reached.", true, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or could not be applied.");
                return new StudioException(502, "The studio rejected the application credentials.", inner: ex);
            case OperationCanceledException:
                return new StudioException(504, "The request took too long.", true, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody.");
                return new StudioException(502, "The studio request failed.", true, ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, string? message, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Mindbody answered HTTP {Status}: {Message}", code, message);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
        return code switch
        {
            401 or 403 => new StudioException(502, "The studio rejected the application credentials.", inner: inner),
            404 => new StudioException(404, reason, inner: inner),
            402 => new StudioException(402, reason, inner: inner),
            408 or 425 or 429 or 503 => new StudioException(503, "The studio is busy; try again shortly.", true, inner),
            >= 500 => new StudioException(502, "The studio failed to process the request.", true, inner),
            _ => new StudioException(409, reason, inner: inner),
        };
    }

    private static string? ReadMessage(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object &&
                e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String)
            {
                return m.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
