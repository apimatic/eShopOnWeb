using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues, caches and refreshes the Mindbody staff user token (valid 24 h) so the app keeps working for weeks.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && DateTimeOffset.UtcNow < _expiresAt - RefreshBefore)
        {
            return token;
        }

        await _gate.WaitAsync(ct);
        try
        {
            // single flight: concurrent callers wait for the one issue call
            if (_token != null && DateTimeOffset.UtcNow < _expiresAt - RefreshBefore)
            {
                return _token;
            }
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token the provider rejected (only if it is still the current one).</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected)
        {
            _token = null;
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var settings = _options.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = settings.SiteId!,
                Body = new MindbodyPublicApi.Models.IssueRequest { Username = settings.Username, Password = settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new StudioException(502, "The studio system did not issue an access token.");
            }

            _token = response.AccessToken;
            _expiresAt = response.Expires ?? DateTimeOffset.UtcNow.AddHours(12);
            _logger.LogInformation("Mindbody staff token issued, expires {Expires:O}", _expiresAt);
            return _token;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Mindbody staff token could not be issued: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio system rejected the studio account's credentials.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new StudioException(504, "The studio system did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Mindbody staff token could not be issued");
            throw new StudioException(502, "The studio system is unreachable.", ex);
        }
    }
}
