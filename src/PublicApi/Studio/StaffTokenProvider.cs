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
/// Owns the one staff user token the app sends in <c>Authorization</c>. The token expires, so it is
/// never captured once: it is re-issued shortly before <c>Expires</c> (a process that runs for weeks
/// keeps working), and dropped when Mindbody refuses it. Credentials are read from the options monitor
/// at each issue, so a rotated staff password is picked up without a restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() + Margin < _expires)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() + Margin < _expires)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Mindbody refused (only if it is still the cached one).</summary>
    public void Invalidate(string refused)
    {
        if (string.Equals(_token, refused, StringComparison.Ordinal))
            _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var s = _settings.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: ct);

            var token = response.AccessToken;
            if (string.IsNullOrWhiteSpace(token))
                throw new MindbodyUnavailableException("Mindbody issued no staff token.");

            _token = token;
            _expires = response.Expires ?? _time.GetUtcNow() + FallbackLifetime;
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires:O}", _expires);
            return token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            // A refusal here is a configuration fault (bad staff login), not something the shopper can fix.
            _logger.LogError("Mindbody refused to issue the staff token: HTTP {Status}", (int)ex.StatusCode);
            throw new MindbodyUnavailableException("The studio system refused the application's login.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Could not issue the Mindbody staff token: {Kind}", ex.GetType().Name);
            throw new MindbodyUnavailableException("The studio system is unavailable.", ex);
        }
    }
}
