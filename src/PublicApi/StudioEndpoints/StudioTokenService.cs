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
/// Holds the studio staff user token. The app runs for weeks, so the token is re-issued whenever
/// it is near its expiry (or was rejected), never fetched once for the life of the process.
/// </summary>
public class StudioTokenService
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioTokenService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioTokenService(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StudioTokenService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current != null && DateTimeOffset.UtcNow < _expires - Margin) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && DateTimeOffset.UtcNow < _expires - Margin) return _token;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new InvalidOperationException("Studio token endpoint returned no token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogInformation("Studio staff token issued; expires {Expires:o}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token the studio rejected so the next call re-issues one.</summary>
    public void Invalidate(string rejected)
    {
        if (string.Equals(_token, rejected, StringComparison.Ordinal)) _token = null;
    }
}
