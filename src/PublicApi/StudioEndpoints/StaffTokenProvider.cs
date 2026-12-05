using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues the studio staff token, caches it until shortly before it expires and re-issues it,
/// so the process keeps working for weeks without a restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _expires - Margin)
        {
            return token;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expires - Margin)
            {
                return _token;
            }

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 1 }, ct);

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new StudioException(502, "The studio did not issue an access token.");
            }

            _token = response.AccessToken;
            // Expires is documented as 24h; fall back to one hour if it is missing or already past.
            var expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _expires = expires > DateTimeOffset.UtcNow ? expires : DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogInformation("Studio staff token issued, valid until {Expires}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token when the provider rejected it.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected)
        {
            _token = null;
        }
    }
}
