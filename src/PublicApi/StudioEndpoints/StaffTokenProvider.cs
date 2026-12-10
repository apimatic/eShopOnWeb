using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff token every Mindbody call is made with. The token lives 24 hours, so it is
/// re-issued shortly before it expires (single-flight) and dropped when Mindbody rejects it.
/// Credentials are re-read from configuration at every issue, so rotation needs no restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CachedToken? _cached;

    public StaffTokenProvider(MindbodyPublicApiClient client, IConfiguration configuration, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _cached;
        if (current is not null && current.ExpiresAt - _time.GetUtcNow() > RefreshMargin)
            return current.Value;

        await _gate.WaitAsync(ct);
        try
        {
            current = _cached;
            if (current is not null && current.ExpiresAt - _time.GetUtcNow() > RefreshMargin)
                return current.Value;

            var settings = MindbodySettings.Read(_configuration);
            var response = await Issue(settings, ct);
            var token = response.AccessToken;
            if (string.IsNullOrWhiteSpace(token))
                throw new StudioException(502, "The studio system did not issue an access token.");

            var expires = response.Expires ?? _time.GetUtcNow() + FallbackLifetime;
            _cached = new CachedToken(token, expires);
            _logger.LogInformation("Studio staff token issued; valid until {Expires:O}.", expires);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token Mindbody refused, so the next call issues a new one (re-reading the credentials).</summary>
    public void Invalidate(string token)
    {
        if (_cached?.Value == token)
        {
            _cached = null;
            _logger.LogWarning("Studio staff token invalidated; a new one will be issued.");
        }
    }

    private async Task<IssueResponse> Issue(MindbodySettings settings, CancellationToken ct)
    {
        if (settings.Validate() is not null)
            throw new StudioException(502, "The studio integration is not configured.");

        try
        {
            return await _client.UserToken.IssueToken(
                new IssueTokenRequest
                {
                    SiteId = settings.SiteId!,
                    Body = new IssueRequest { Username = settings.Username, Password = settings.Password },
                },
                new RequestOptions { MaxRetries = 0 },
                ct);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            _logger.LogError("Issuing the studio staff token failed: {Failure}", MindbodyGateway.Describe(ex));
            throw MindbodyGateway.Translate(ex, write: false);
        }
    }

    private sealed record CachedToken(string Value, DateTimeOffset ExpiresAt);
}
