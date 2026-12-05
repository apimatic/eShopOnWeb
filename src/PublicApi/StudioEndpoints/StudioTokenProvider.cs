using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues, caches and renews the Mindbody staff token. The token has an expiry; the app runs for weeks,
/// so it is renewed shortly before <c>Expires</c> (and on demand after a 401). Renewals are serialised.
/// </summary>
public class StudioTokenProvider
{
    private static readonly TimeSpan RenewMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _renewAt;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings.Value;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _time.GetUtcNow() < _renewAt)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _time.GetUtcNow() < _renewAt)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Mindbody refused, unless another caller already replaced it.</summary>
    public void Invalidate(string refused)
    {
        if (ReferenceEquals(_token, refused) || _token == refused)
            _renewAt = DateTimeOffset.MinValue;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = _settings.SiteId!,
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
        }, requestOptions: new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 1 }, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new StudioException(502, "The studio did not issue an access token.");

        var now = _time.GetUtcNow();
        var expires = response.Expires ?? now + FallbackLifetime;
        var renewAt = expires - RenewMargin;
        if (renewAt <= now)
            renewAt = now + TimeSpan.FromMinutes(1);

        _token = response.AccessToken;
        _renewAt = renewAt;
        return _token;
    }
}
