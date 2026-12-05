using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and caches the Mindbody staff user token that every call needs. The token is replaced well before it
/// expires (or at once when Mindbody refuses it), so the process can run for weeks without a restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptions<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings)
        : this(client, settings, TimeProvider.System)
    {
    }

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, TimeProvider time)
    {
        _client = client;
        _settings = settings;
        _time = time;
    }

    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expiresAt - RefreshMargin)
            return current;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expiresAt - RefreshMargin)
                return _token;

            var s = _settings.Value;
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio did not issue an access token.");

            _token = response.AccessToken;
            _expiresAt = response.Expires ?? _time.GetUtcNow() + FallbackLifetime;
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token if it is still the one that was refused.</summary>
    public void Invalidate(string refusedToken)
    {
        if (_token == refusedToken)
            _token = null;
    }
}
