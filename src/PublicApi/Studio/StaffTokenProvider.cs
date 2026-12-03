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
/// Holds the one staff user token used for every Mindbody call that needs one.
/// The token is re-issued (not renewed: renewals are capped) well before it expires, so a process
/// that runs for weeks keeps working. One caller refreshes; the others wait for it.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodyOptions> options, ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            current = _token;
            if (current is not null && _time.GetUtcNow() < _expires - RefreshMargin)
                return current;

            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token Mindbody refused, so the next caller issues a new one.</summary>
    public void Invalidate(string token)
    {
        if (_token == token) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _options.SiteId!,
                Body = new IssueRequest { Username = _options.Username, Password = _options.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio system did not issue an access token.");

            _expires = response.Expires ?? _time.GetUtcNow() + FallbackLifetime;
            _token = response.AccessToken;
            _logger.LogInformation("Issued a studio staff token valid until {Expires}", _expires);
            return response.AccessToken;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Issuing the studio staff token failed with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(503, "The studio system is not available right now (staff sign-in failed).", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Issuing the studio staff token failed");
            throw new StudioException(503, "The studio system is not reachable right now.", ex);
        }
    }
}
