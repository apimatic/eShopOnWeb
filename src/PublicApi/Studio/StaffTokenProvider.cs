using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the one Mindbody staff token every call uses. It lives 24 hours, so it is re-issued shortly
/// before it expires (or when a call is refused as unauthorised) and the app keeps working for weeks.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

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
        var current = _token;
        if (current is not null && _expires - _time.GetUtcNow() > RefreshMargin) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - _time.GetUtcNow() > RefreshMargin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token if it is still <paramref name="rejected"/> (another caller may have re-issued it).</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = _settings.SiteId,
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
        }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

        if (string.IsNullOrEmpty(response.AccessToken))
            throw new InvalidOperationException("Mindbody issued no access token.");

        _expires = response.Expires ?? _time.GetUtcNow().Add(FallbackLifetime);
        _token = response.AccessToken;
        _logger.LogInformation("Issued a new Mindbody staff token, valid until {Expires}", _expires);
        return _token;
    }
}
