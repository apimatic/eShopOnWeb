using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token that the Mindbody operations need. Single-flight, in memory only, and
/// re-issued shortly before it expires so a process that runs for weeks keeps working. After a restart a fresh
/// token is simply issued.
/// </summary>
public sealed class StaffTokenProvider
{
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _refreshAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _time.GetUtcNow() < _refreshAt)
        {
            return token;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token != null && _time.GetUtcNow() < _refreshAt)
            {
                return _token;
            }

            return await IssueAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget <paramref name="rejected"/> (the provider refused it) so the next call issues a new one.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected)
        {
            _token = null;
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var issued = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new RequestOptions { MaxRetries = 0 }, ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(issued.AccessToken))
            {
                throw StudioException.Upstream("studio_unavailable", "The studio system did not issue an access token.");
            }

            var now = _time.GetUtcNow();
            var expires = issued.Expires ?? now.AddMinutes(30);
            var life = expires - now;
            if (life <= TimeSpan.Zero)
            {
                life = TimeSpan.FromMinutes(1);
            }

            // Refresh with a margin of 10% of the token's life (at most 30 minutes, at least 30 seconds).
            var margin = TimeSpan.FromTicks(Math.Clamp(life.Ticks / 10, TimeSpan.FromSeconds(30).Ticks, TimeSpan.FromMinutes(30).Ticks));
            _refreshAt = life > margin ? expires - margin : now;
            _token = issued.AccessToken;
            _logger.LogInformation("Studio staff token issued; refreshes at {RefreshAt:O}", _refreshAt);
            return _token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _logger.LogError("Studio staff token refused with HTTP {Status}", (int)ex.StatusCode);
            throw StudioException.Upstream("studio_unavailable", "The studio system refused the integration's credentials.", ex);
        }
    }
}
