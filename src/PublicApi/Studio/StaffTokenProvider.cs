using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token. A token lives about 24 hours and the app runs for weeks, so the token is
/// renewed ahead of its expiry (and on demand when Mindbody rejects it); one caller at a time issues it.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MinReissueGap = TimeSpan.FromSeconds(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private DateTimeOffset _issuedAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <param name="rejected">A token Mindbody just refused; it is replaced (at most once every 30 s).</param>
    public async Task<string> GetAsync(CancellationToken ct, string? rejected = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token is not null)
            {
                var expiringSoon = now >= _expires - RenewBefore;
                var refused = rejected is not null && rejected == _token && now - _issuedAt > MinReissueGap;
                if (!expiringSoon && !refused) return _token;
            }

            var response = await IssueAsync(ct);
            _token = response.AccessToken!;
            _issuedAt = now;
            _expires = response.Expires ?? now.AddHours(1);
            _logger.LogInformation("Studio staff token issued; expires {Expires:o}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IssueResponse> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(502, "The studio did not issue an access token.");
            return response;
        }
        catch (StudioException) { throw; }
        catch (ApiException ex)
        {
            // Our credentials were refused or the response was unreadable: not the caller's fault.
            _logger.LogError("Studio staff token request failed: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio service is unavailable.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new StudioException(504, "The studio service did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Studio staff token request failed");
            throw new StudioException(502, "The studio service is unavailable.", ex);
        }
    }
}
