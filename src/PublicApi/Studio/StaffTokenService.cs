using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token every Mindbody call is made with. One token for the whole process, issued
/// single-flight and re-issued before it expires, so the app keeps working for weeks without a restart.
/// </summary>
public class StaffTokenService
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StaffTokenService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile string? _token;
    private DateTimeOffset _renewAt = DateTimeOffset.MinValue;

    public StaffTokenService(MindbodyPublicApiClient client, IConfiguration configuration, ILogger<StaffTokenService> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _renewAt) return token;

        await _gate.WaitAsync(ct);
        try
        {
            token = _token;
            if (token is not null && DateTimeOffset.UtcNow < _renewAt) return token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Mindbody refused, unless a newer one has already replaced it.</summary>
    public void Invalidate(string refused)
    {
        if (string.Equals(_token, refused, StringComparison.Ordinal))
        {
            _renewAt = DateTimeOffset.MinValue;
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var section = _configuration.GetSection(MindbodySettings.SectionName);
        var request = new IssueTokenRequest
        {
            SiteId = section["SiteId"] ?? string.Empty,
            Body = new IssueRequest { Username = section["Username"], Password = section["Password"] }
        };

        // Issuing a token changes nothing at Mindbody, so a connection failure is retried once here; the SDK
        // itself does not resend this POST.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await _client.UserToken.IssueToken(request, new RequestOptions { MaxRetries = 0 }, ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                {
                    throw new StudioException(502, "The studio system did not return an access token.");
                }

                var expires = response.Expires ?? DateTimeOffset.UtcNow + FallbackLifetime;
                _renewAt = expires - RenewBefore;
                if (_renewAt <= DateTimeOffset.UtcNow) _renewAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1);
                _token = response.AccessToken;
                _logger.LogInformation("Studio staff token issued; renewal due {RenewAt:o}", _renewAt);
                return response.AccessToken;
            }
            catch (SdkConnectionException) when (attempt == 0 && !ct.IsCancellationRequested)
            {
                _logger.LogWarning("Studio staff token request failed to connect; retrying once");
            }
            catch (SdkConnectionException ex)
            {
                throw new StudioException(502, "The studio system could not be reached.", inner: ex);
            }
            catch (ApiException<MindbodyPublicApi.Errors.IssueTokenError> ex)
            {
                // Our own credentials are wrong: nothing the caller can fix.
                _logger.LogError("Studio staff token refused with HTTP {Status}: check Mindbody:Username, Mindbody:Password and Mindbody:SiteId", (int)ex.StatusCode);
                throw new StudioException(503, "The studio system is not available right now.", inner: ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw new StudioException(502, "The studio system returned an unreadable response.", inner: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Studio API key is missing or could not be applied");
                throw new StudioException(503, "The studio system is not available right now.", inner: ex);
            }
        }
    }
}
