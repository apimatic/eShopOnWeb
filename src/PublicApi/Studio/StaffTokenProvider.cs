using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token. The token is issued from the configured username and password,
/// re-issued shortly before it expires, and on demand after a 401/403. Nothing is read once at startup,
/// so the app keeps working for weeks.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct, string? rejectedToken = null)
    {
        var current = _token;
        if (current != null && current != rejectedToken && _expires - _time.GetUtcNow() > RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            // another caller may have refreshed while we waited
            if (_token != null && _token != rejectedToken && _expires - _time.GetUtcNow() > RefreshMargin)
                return _token;

            var s = _settings.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(
                    new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                    {
                        SiteId = s.SiteId!,
                        Body = new MindbodyPublicApi.Models.IssueRequest { Username = s.Username, Password = s.Password },
                    }, cancellationToken: ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw StudioException.Unavailable("The studio staff login returned no token.");

                _token = response.AccessToken;
                _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Studio staff token issued, expires {Expires:o}", _expires);
                return _token;
            }
            catch (MindbodyPublicApi.Core.Exceptions.ApiException<MindbodyPublicApi.Errors.IssueTokenError> ex)
            {
                _logger.LogError("Studio staff token refused with HTTP {Status}", (int)ex.StatusCode);
                throw StudioException.Unavailable("The studio staff login is unavailable.", ex);
            }
            catch (SdkException ex) when (ex is not ApiException<MindbodyPublicApi.Errors.IssueTokenError>)
            {
                _logger.LogError(ex, "Studio staff token could not be issued");
                throw StudioException.Unavailable("The studio staff login is unavailable.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
