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
/// Holds the studio staff user token. It is issued on demand, shared by all callers and re-issued
/// before it expires, so the app keeps working for weeks without a restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _refreshAt = DateTimeOffset.MinValue;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _time.GetUtcNow() < _refreshAt) return token;
        return await IssueAsync(token, ct);
    }

    /// <summary>Drops a token the server rejected (only if it is still the current one).</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _refreshAt = DateTimeOffset.MinValue;
    }

    private async Task<string> IssueAsync(string? stale, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while this one waited.
            if (_token is not null && _time.GetUtcNow() < _refreshAt) return _token;

            var s = _settings.CurrentValue;
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password }
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new InvalidOperationException("Mindbody issued no access token.");

            var now = _time.GetUtcNow();
            var lifetime = response.Expires is { } expires ? expires - now : DefaultLifetime;
            var usable = lifetime - RefreshMargin;
            if (usable < TimeSpan.FromMinutes(1)) usable = TimeSpan.FromMinutes(1);
            _token = response.AccessToken;
            _refreshAt = now + usable;
            _logger.LogInformation("Mindbody staff token issued; refresh in {Minutes:F0} minutes", usable.TotalMinutes);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
