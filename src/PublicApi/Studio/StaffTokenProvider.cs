using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues the staff user token that every studio call is made with, caches it until shortly before it expires and
/// re-issues it (single flight) when it is expired or a call was refused with 401/403.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodyOptions options, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _expiresAt - Margin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expiresAt - Margin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops <paramref name="rejected"/> if it is still the cached token (another caller may already have replaced it).</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
        {
            SiteId = _options.SiteId!,
            Body = new MindbodyPublicApi.Models.IssueRequest { Username = _options.Username, Password = _options.Password },
        }, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new InvalidOperationException("The studio did not return an access token.");

        _token = response.AccessToken;
        _expiresAt = response.Expires ?? DateTimeOffset.UtcNow + FallbackLifetime;
        _logger.LogInformation("Issued a studio staff token valid until {Expires}", _expiresAt);
        return _token;
    }
}
