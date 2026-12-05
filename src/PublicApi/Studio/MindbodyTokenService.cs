using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and caches the studio staff user token. The token is re-issued shortly before it expires,
/// when the configured credentials change, or when the studio rejects it, so the app keeps working for weeks.
/// </summary>
public sealed class MindbodyTokenService
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyTokenService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;
    private string _issuedFor = string.Empty;

    public MindbodyTokenService(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<MindbodyTokenService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var credentials = _settings.SiteId + "\n" + _settings.Username + "\n" + _settings.Password;
            if (_token is not null && credentials == _issuedFor && DateTimeOffset.UtcNow < _expires - RefreshMargin)
                return _token;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new InvalidOperationException("The studio issued no access token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _issuedFor = credentials;
            _logger.LogInformation("Studio staff token issued, expires {Expires}", _expires);
            return _token;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Forget a token the studio rejected (only if it is still the cached one).</summary>
    public async Task InvalidateAsync(string rejected)
    {
        await _lock.WaitAsync();
        try
        {
            if (_token == rejected) _token = null;
        }
        finally
        {
            _lock.Release();
        }
    }
}
