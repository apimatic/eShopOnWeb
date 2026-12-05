using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues and caches the studio staff user token every Mindbody call carries. The token lives 24h; it is
/// re-issued 30 minutes before it expires (so a process running for weeks never uses a dead token) and
/// on demand when Mindbody rejects it. Single-flight: concurrent callers share one IssueToken call.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(30);
    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<StudioOptions> _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _refreshAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<StudioOptions> options)
    {
        _client = client;
        _options = options;
        _time = TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _time.GetUtcNow() < _refreshAt) return token;
        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _time.GetUtcNow() < _refreshAt) return _token;
            return await IssueAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Drops the cached token if it is still the one that was rejected.</summary>
    public async Task InvalidateAsync(string rejected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { if (_token == rejected) { _token = null; } }
        finally { _gate.Release(); }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var o = _options.CurrentValue;
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = o.SiteId!,
            Body = new IssueRequest { Username = o.Username, Password = o.Password },
        }, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new StudioException(502, "The studio did not issue an access token.", "studio_auth");
        var now = _time.GetUtcNow();
        var expires = response.Expires ?? now.AddHours(12);
        var lifetime = expires - now;
        var capped = now.AddHours(12);
        _refreshAt = lifetime > Margin * 2
            ? (expires - Margin < capped ? expires - Margin : capped)
            : now.AddMinutes(10);
        _token = response.AccessToken;
        return _token;
    }
}
