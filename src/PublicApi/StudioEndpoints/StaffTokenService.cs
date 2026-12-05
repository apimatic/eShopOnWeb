using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token. It is issued on demand, shared by concurrent callers, and replaced
/// well before it expires so the app keeps working for weeks without a restart.
/// </summary>
public class StaffTokenService
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenService> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenService(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<StaffTokenService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token (when it was refused) so the next call issues a new one.</summary>
    public async Task InvalidateAsync(string refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == refused)
                _token = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = _settings.SiteId!,
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
        }, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new StudioException(502, "The studio did not issue an access token.");

        _token = response.AccessToken;
        _expires = response.Expires ?? _time.GetUtcNow() + FallbackLifetime;
        _logger.LogInformation("Studio staff token issued; it expires at {Expires:o}", _expires);
        return _token;
    }
}
