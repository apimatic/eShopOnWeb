using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token. The token lives 24 hours, the app runs for weeks:
/// it is re-issued (single flight) when missing or within 30 minutes of expiry, and dropped on a refusal.
/// Username and password are read at every issue, so a rotated password needs no restart.
/// </summary>
public sealed class StudioTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StudioTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<StudioTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current != null && DateTimeOffset.UtcNow < _expires - RefreshMargin) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && DateTimeOffset.UtcNow < _expires - RefreshMargin) return _token;
            var o = _options.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = o.SiteId!,
                    Body = new IssueRequest { Username = o.Username, Password = o.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw new StudioException(503, "studio_unavailable", "The studio system did not issue an access token.");
                _token = response.AccessToken;
                _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
                _logger.LogInformation("Studio staff token issued, valid until {Expires}", _expires);
                return _token;
            }
            catch (StudioException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (ApiException ex)
            {
                _logger.LogWarning("Studio token request refused with status {Status}", (int)ex.StatusCode);
                throw new StudioException(503, "studio_unavailable", "The studio system is not available right now.", ex);
            }
            catch (SdkException ex)
            {
                _logger.LogWarning(ex, "Studio token request failed");
                throw new StudioException(503, "studio_unavailable", "The studio system is not available right now.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token if it is still the one that was refused.</summary>
    public void Invalidate(string used)
    {
        if (_token == used) _token = null;
    }
}
