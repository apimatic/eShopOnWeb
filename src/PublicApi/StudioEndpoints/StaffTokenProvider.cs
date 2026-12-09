using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token (Mindbody tokens expire after ~24h). The process runs for weeks, so the token is
/// renewed ahead of its expiry, and dropped when the provider rejects it.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RenewMargin = TimeSpan.FromMinutes(60);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Cached? _cached;

    private sealed record Cached(string Token, DateTimeOffset Expires);

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var c = _cached;
        if (c != null && c.Expires - _time.GetUtcNow() > RenewMargin) return c.Token;

        await _gate.WaitAsync(ct);
        try
        {
            c = _cached;
            if (c != null && c.Expires - _time.GetUtcNow() > RenewMargin) return c.Token;

            var response = await _client.UserToken.IssueToken(
                new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new MindbodyPublicApi.Models.IssueRequest
                    {
                        Username = _settings.Username,
                        Password = _settings.Password
                    }
                },
                cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new InvalidOperationException("Mindbody issued an empty staff token.");

            var expires = response.Expires ?? _time.GetUtcNow().AddHours(12);
            _cached = new Cached(response.AccessToken, expires);
            _logger.LogInformation("Mindbody staff token issued; expires {Expires:o}", expires);
            return response.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token the provider rejected (only if it is still the cached one).</summary>
    public void Invalidate(string token)
    {
        var c = _cached;
        if (c != null && c.Token == token) _cached = null;
    }
}
