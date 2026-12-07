using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and caches the Mindbody staff user token (24 h life). The token is re-issued before it
/// expires, under a single-flight lock, so a process that runs for weeks keeps working. The
/// username and password never leave this class.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<StaffTokenProvider> logger,
        TimeProvider? clock = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _clock.GetUtcNow() < _expires - RefreshMargin)
        {
            return token;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _clock.GetUtcNow() < _expires - RefreshMargin)
            {
                return _token;
            }

            _logger.LogInformation("Issuing a Mindbody staff token");
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new InvalidOperationException("Mindbody issued no access token.");
            }

            _token = response.AccessToken;
            _expires = response.Expires ?? _clock.GetUtcNow().AddHours(23);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token if it is still the rejected one.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected)
        {
            _token = null;
        }
    }
}
