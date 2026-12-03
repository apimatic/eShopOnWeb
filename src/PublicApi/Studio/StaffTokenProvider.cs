using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the one service staff token all Mindbody calls use. Re-issues it before it expires
/// (single flight), so the app keeps working for weeks without a restart.
/// </summary>
public class StaffTokenProvider
{
    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _refreshAt;
    private DateTimeOffset _failedUntil;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct, string? staleToken = null)
    {
        var current = _token;
        if (current != null && current != staleToken && _time.GetUtcNow() < _refreshAt) return current;

        await _gate.WaitAsync(ct);
        try
        {
            // re-check inside the lock: another caller may have issued while we waited
            if (_token != null && _token != staleToken && _time.GetUtcNow() < _refreshAt) return _token;
            if (_time.GetUtcNow() < _failedUntil)
                throw new StudioException(503, "upstream_unavailable", "The studio service is temporarily unavailable.");

            var s = _settings.CurrentValue;
            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _failedUntil = _time.GetUtcNow().AddSeconds(10);
                _logger.LogError("Mindbody staff token could not be issued: {Error}", ex.GetType().Name);
                throw new StudioException(503, "upstream_unavailable", "The studio service is temporarily unavailable.", ex);
            }

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(503, "upstream_unavailable", "The studio service is temporarily unavailable.");

            var now = _time.GetUtcNow();
            var expires = response.Expires ?? now.AddHours(1);
            var lifetime = expires - now;
            if (lifetime < TimeSpan.FromMinutes(2)) lifetime = TimeSpan.FromMinutes(2);
            // refresh well before expiry: 30 minutes, or a quarter of a short lifetime
            var margin = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(30).Ticks, lifetime.Ticks / 4));
            _refreshAt = now + lifetime - margin;
            _token = response.AccessToken;
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
