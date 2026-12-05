using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the staff user token every Mindbody call runs on. The token lives 24h; it is reissued shortly before
/// it expires (single flight) or when a call was refused with 401, so a process that runs for weeks keeps working.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings)
    {
        _client = client;
        _settings = settings.Value;
        _time = TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current != null && _time.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new InvalidOperationException("Mindbody issued no staff token.");

            _token = response.AccessToken;
            // Expires is UTC; without it assume a short life so we reissue soon.
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drop a token Mindbody refused (only if it is still the cached one).</summary>
    public void Invalidate(string refused)
    {
        if (_token == refused) _token = null;
    }
}
