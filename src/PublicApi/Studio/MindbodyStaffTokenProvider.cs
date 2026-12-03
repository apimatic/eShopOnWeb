using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Keeps one staff user token alive for the life of the process. The token expires, so it is
/// re-issued shortly before expiry (single-flight) and on demand after the server rejects it.
/// </summary>
public class MindbodyStaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyStaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public MindbodyStaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings,
        ILogger<MindbodyStaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && DateTimeOffset.UtcNow < _expires - Margin) return token;
        return await RefreshAsync(token, ct);
    }

    /// <summary>Drops a token the server refused; the next call issues a new one.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }

    private async Task<string> RefreshAsync(string? stale, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var current = _token;
            if (current != null && DateTimeOffset.UtcNow < _expires - Margin) return current;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(503, "The studio system did not issue an access token.");

            _token = response.AccessToken;
            // Expires is documented as UTC; fall back to a conservative lifetime when absent.
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogInformation("Mindbody staff token issued; expires {Expires}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
