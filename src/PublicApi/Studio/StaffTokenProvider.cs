using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Keeps the studio's staff user token. The token expires (24h), so it is re-issued shortly before expiry
/// and on demand, which keeps a process that runs for weeks working without a restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires = DateTimeOffset.MinValue;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    /// <param name="rejectedToken">A token Mindbody just refused; forces a re-issue.</param>
    public async Task<string> GetAsync(CancellationToken ct, string? rejectedToken = null)
    {
        var current = _token;
        if (current != null && current != rejectedToken && DateTimeOffset.UtcNow < _expires - Margin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while we waited.
            if (_token != null && _token != rejectedToken && DateTimeOffset.UtcNow < _expires - Margin)
                return _token;

            var s = _settings.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, new RequestOptions { MaxRetries = 0 }, ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw new StudioException(502, "The studio system did not issue an access token.");

                _token = response.AccessToken;
                _expires = response.Expires is { } e && e > DateTimeOffset.UtcNow
                    ? e
                    : DateTimeOffset.UtcNow + FallbackLifetime;
                _logger.LogInformation("Studio staff token issued, valid until {Expires}", _expires);
                return _token;
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Could not issue the studio staff token");
                throw new StudioException(502, "The studio system could not be reached with the configured staff account.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
