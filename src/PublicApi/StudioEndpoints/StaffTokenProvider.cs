using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the staff user token for the configured Mindbody user. The token lives 24 hours; it is re-issued
/// (single-flight) shortly before it expires, so the app keeps working for weeks without a restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, TimeProvider time)
    {
        _client = client;
        _settings = settings;
        _time = time;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (IsFresh()) return _token!;

        await _gate.WaitAsync(ct);
        try
        {
            if (IsFresh()) return _token!;

            var s = _settings.CurrentValue;
            var response = await _client.UserToken.IssueToken(
                new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new MindbodyPublicApi.Models.IssueRequest { Username = s.Username, Password = s.Password },
                },
                new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 1 },
                ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new InvalidOperationException("The studio issued no access token.");

            _token = response.AccessToken;
            // Expires is UTC; when absent assume a short life so we re-issue soon.
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token the studio refused so the next call issues a new one.</summary>
    public void Invalidate(string token)
    {
        if (_token == token) _token = null;
    }

    private bool IsFresh() => _token is not null && _expires - _time.GetUtcNow() > RefreshMargin;
}
