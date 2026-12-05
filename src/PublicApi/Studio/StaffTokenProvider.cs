using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues the studio staff token and keeps it fresh. The token lives 24 hours; the app runs for weeks, so it is
/// re-issued ahead of expiry instead of waiting for a refusal. Single-flight: one issue serves every waiting call.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioOptions _options;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, StudioOptions options, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _expires - Margin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expires - Margin) return _token;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _options.SiteId,
                Body = new IssueRequest { Username = _options.Username, Password = _options.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(502, "provider_auth", "The studio system issued no staff token.");

            _token = response.AccessToken;
            // Without an expiry, assume a short life so the next call re-issues.
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogInformation("Studio staff token issued, valid until {Expires:u}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token the provider refused, unless a newer one was already issued.</summary>
    public void Invalidate(string refused)
    {
        if (_token == refused) _token = null;
    }
}
