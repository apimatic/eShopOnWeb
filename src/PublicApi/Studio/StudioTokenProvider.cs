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
/// Holds the staff user token every studio call needs. The token lives 24 hours; it is reissued (not renewed, which is
/// capped) before it expires, one caller at a time, so the app keeps working for weeks without a restart.
/// </summary>
public class StudioTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(15);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StudioTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, ILogger<StudioTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _expires - RefreshMargin) return Task.FromResult(token);
        return IssueAsync(token, ct);
    }

    /// <summary>Replaces a token the provider refused; callers racing on the same refused token share one issue.</summary>
    public Task<string> RefreshAsync(string refused, CancellationToken ct) => IssueAsync(refused, ct);

    private async Task<string> IssueAsync(string? seen, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Someone else may have issued a new token while we waited.
            if (_token is not null && _token != seen && DateTimeOffset.UtcNow < _expires - RefreshMargin) return _token;

            var s = _settings.CurrentValue;
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password }
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio login did not return a token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(23);
            _logger.LogInformation("Studio staff token issued, expires {Expires:u}", _expires);
            return _token;
        }
        catch (MindbodyPublicApi.Core.Exceptions.ApiException ex)
        {
            _logger.LogError("Studio login rejected: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(503, "The studio login was rejected.", ex);
        }
        finally
        {
            _gate.Release();
        }
    }
}
