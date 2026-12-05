using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues and caches the staff user token Mindbody needs for staff-only calls. The token expires, so it is re-issued
/// shortly before expiry (and on demand after Mindbody refuses it) for as long as the process runs.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time)
    {
        _client = client;
        _settings = settings;
        _time = time;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expires - RefreshMargin) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin) return _token;
            await IssueAsync(ct);
            return _token!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drop a token Mindbody refused so the next call issues a new one.</summary>
    public async Task InvalidateAsync(string refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == refused) _token = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = _settings.SiteId,
            Body = new MindbodyPublicApi.Models.IssueRequest { Username = _settings.Username, Password = _settings.Password }
        }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new InvalidOperationException("Mindbody issued no access token.");
        _token = response.AccessToken;
        // `Expires` is UTC; if it is missing assume the documented 24h.
        _expires = response.Expires ?? _time.GetUtcNow().AddHours(24);
    }
}
