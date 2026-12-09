using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Holds the studio staff user token; re-issues it shortly before it expires so the app can run for weeks.</summary>
public sealed class StudioTokenService
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioTokenService(MindbodyPublicApiClient client, MindbodySettings settings)
    {
        _client = client;
        _settings = settings;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is { } cached && DateTimeOffset.UtcNow < _expires - RefreshMargin) return cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is { } again && DateTimeOffset.UtcNow < _expires - RefreshMargin) return again;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token (after a 401) if it is still the one the caller used.</summary>
    public void Invalidate(string usedToken)
    {
        if (_token == usedToken) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(
            new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new MindbodyPublicApi.Models.IssueRequest { Username = _settings.Username, Password = _settings.Password }
            },
            new RequestOptions { MaxRetries = 1 },
            ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
        {
            throw new StudioException(502, "The studio service did not issue an access token.");
        }

        _token = response.AccessToken;
        _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
        return _token;
    }
}
