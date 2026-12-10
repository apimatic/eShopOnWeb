using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues and caches the Mindbody staff user token. The token expires and the app runs for weeks,
/// so it is re-issued shortly before expiry (and on demand after a 401). Never persisted.
/// </summary>
public class StudioTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires = DateTimeOffset.MinValue;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings)
    {
        _client = client;
        _settings = settings;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expires - Margin)
                return _token;

            var s = _settings.CurrentValue;
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio system did not issue an access token.");

            _token = response.AccessToken;
            // If Mindbody omits the expiry, re-issue after an hour rather than never.
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate(string staleToken)
    {
        _gate.Wait();
        try
        {
            if (_token == staleToken)
            {
                _token = null;
                _expires = DateTimeOffset.MinValue;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
