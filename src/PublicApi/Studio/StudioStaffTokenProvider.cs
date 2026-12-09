using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues, caches and refreshes the Mindbody staff user token (it expires; the app runs for weeks).
/// One refresh at a time; the token is re-issued before it expires.
/// </summary>
public sealed class StudioStaffTokenProvider
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioStaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioStaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<StudioStaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var t = _token;
        if (t != null && _expires - DateTimeOffset.UtcNow > RefreshBefore)
            return t;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _expires - DateTimeOffset.UtcNow > RefreshBefore)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token the provider refused so the next call issues a new one.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        _logger.LogInformation("Issuing Mindbody staff token");
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = _settings.SiteId,
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
        }, new RequestOptions { MaxRetries = 0 }, ct);

        if (string.IsNullOrEmpty(response.AccessToken))
            throw new InvalidOperationException("Mindbody returned no access token");
        _token = response.AccessToken;
        // Never trust a missing expiry: assume one hour so it is refreshed soon.
        _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
        return _token;
    }
}
