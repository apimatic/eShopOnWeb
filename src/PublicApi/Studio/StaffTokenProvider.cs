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
/// Holds the studio staff user token. The token lives for a day, so it is re-issued from the configured
/// credentials shortly before it expires (and whenever Mindbody refuses it); it is never cached forever.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _time.GetUtcNow() < _expiresAt - RefreshMargin)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expiresAt - RefreshMargin)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Mindbody refused, unless it has already been replaced.</summary>
    public void Invalidate(string refusedToken)
    {
        if (string.Equals(_token, refusedToken, StringComparison.Ordinal))
            _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = _settings.SiteId!,
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
        }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 1 }, ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw StudioException.Unavailable("The studio did not issue an access token.");

        _token = response.AccessToken;
        _expiresAt = response.Expires?.ToUniversalTime() ?? _time.GetUtcNow() + FallbackLifetime;
        _logger.LogInformation("Studio staff token issued; valid until {ExpiresAt:o}", _expiresAt);
        return _token;
    }
}
