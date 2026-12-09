using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token. Mindbody expires it after 24 hours without notice, and this app
/// runs for weeks, so it is re-issued before it expires (single flight) and dropped when Mindbody
/// refuses it.
/// </summary>
public sealed class StudioTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(12);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile string? _token;
    private DateTimeOffset _expires;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<StudioTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _expires - _time.GetUtcNow() > RefreshMargin)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            token = _token;
            if (token != null && _expires - _time.GetUtcNow() > RefreshMargin)
                return token;

            try
            {
                var s = _settings.CurrentValue;
                var issued = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new MindbodyPublicApi.Models.IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(issued.AccessToken))
                    throw new StudioException(503, "The studio service did not issue an access token.");

                _token = issued.AccessToken;
                _expires = issued.Expires ?? _time.GetUtcNow().Add(FallbackLifetime);
                _logger.LogInformation("Studio staff token issued, expires {Expires}", _expires);
                return issued.AccessToken;
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                // Keep serving the old token while it is still valid.
                if (token != null && _expires > _time.GetUtcNow())
                {
                    _logger.LogWarning("Studio token refresh failed ({Type}); keeping the current token", ex.GetType().Name);
                    return token;
                }
                if (ex is ApiException api)
                    _logger.LogError("Studio token issue failed with HTTP {Status}", (int)api.StatusCode);
                else
                    _logger.LogError(ex, "Studio token issue failed");
                throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token the studio refused.</summary>
    public void Invalidate(string refused)
    {
        if (_token == refused)
            _token = null;
    }
}
