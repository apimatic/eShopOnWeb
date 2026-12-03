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
/// Issues and caches the staff user token that Mindbody needs on most calls. The token lives 24h, so a
/// long-running app re-issues it (single-flight) shortly before it expires. Credentials are read from the
/// options monitor on each issue, so a rotated password works without a restart.
/// </summary>
public class StaffTokenService
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenService(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, ILogger<StaffTokenService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _expires - DateTimeOffset.UtcNow > RefreshMargin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _expires - DateTimeOffset.UtcNow > RefreshMargin) return _token;
            var s = _settings.CurrentValue;
            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);
            }
            catch (Exception ex) when (ex is MindbodyPublicApi.Core.Exceptions.SdkException)
            {
                // Never surface provider detail for our own credentials to a shopper.
                _logger.LogError("Mindbody staff token could not be issued: {Error}", ex.GetType().Name);
                throw new StudioException(502, "The studio system is temporarily unavailable.", inner: ex);
            }
            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(502, "The studio system is temporarily unavailable.");
            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(23);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token (it was rejected); the next call issues a new one.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }
}
