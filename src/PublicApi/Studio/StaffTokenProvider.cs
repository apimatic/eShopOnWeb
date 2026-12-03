using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and caches the studio's staff token. The token lives about 24 hours and the app runs for weeks, so it is
/// re-issued (single flight) well before it expires, and again when Mindbody rejects it.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(60);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _refreshAt;
    private DateTimeOffset _failedUntil;
    private string? _failureMessage;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _refreshAt)
        {
            return token;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _refreshAt)
            {
                return _token;
            }

            if (DateTimeOffset.UtcNow < _failedUntil)
            {
                throw new StudioException(424, _failureMessage ?? "The studio could not be reached.");
            }

            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token if it is still the one that was rejected.</summary>
    public void Invalidate(string rejected)
    {
        if (string.Equals(_token, rejected, StringComparison.Ordinal))
        {
            _token = null;
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var o = _options.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = o.SiteId!,
                Body = new IssueRequest { Username = o.Username, Password = o.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new StudioException(424, "The studio did not issue an access token.");
            }

            _token = response.AccessToken;
            var expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _refreshAt = expires - RefreshMargin;
            if (_refreshAt <= DateTimeOffset.UtcNow)
            {
                _refreshAt = DateTimeOffset.UtcNow.AddMinutes(5);
            }

            _logger.LogWarning("Mindbody staff token issued; refresh due at {RefreshAt:o}", _refreshAt);
            return _token;
        }
        catch (ApiException ex)
        {
            _token = null;
            _failureMessage = "The studio rejected the integration's credentials.";
            _failedUntil = DateTimeOffset.UtcNow + FailureCooldown;
            _logger.LogError("Mindbody IssueToken failed with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(424, _failureMessage, ex);
        }
        catch (SdkException ex) when (ex is SdkConnectionException or AuthSchemeException)
        {
            _logger.LogError(ex, "Mindbody IssueToken could not be completed");
            throw new StudioException(424, "The studio could not be reached.", ex);
        }
    }
}
