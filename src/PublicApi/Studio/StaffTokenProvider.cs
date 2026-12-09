using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token, re-issuing it before it expires so the app can run for weeks.
/// Single-flight: concurrent callers share one IssueToken call.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IConfiguration configuration,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _clock = TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _clock.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _clock.GetUtcNow() < _expires - RefreshMargin)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token Mindbody rejected (only if it is still the current one).</summary>
    public void Invalidate(string rejected)
    {
        if (string.Equals(_token, rejected, StringComparison.Ordinal))
            _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var o = _configuration.GetSection(MindbodyOptions.SectionName).Get<MindbodyOptions>() ?? new();
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = o.SiteId!,
                Body = new IssueRequest { Username = o.Username, Password = o.Password },
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio system did not issue an access token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _clock.GetUtcNow().AddHours(1);
            _logger.LogInformation("Issued a studio staff token valid until {Expires}", _expires);
            return _token;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Studio token request was refused with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio system is temporarily unavailable.", inner: ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Studio token request failed");
            throw new StudioException(503, "The studio system is temporarily unavailable.", inner: ex);
        }
    }
}
