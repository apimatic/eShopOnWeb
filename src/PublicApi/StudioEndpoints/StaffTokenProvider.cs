using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff token and re-issues it before it expires, so a process that runs for
/// weeks never presents an expired token. One caller issues; the others wait for that result.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(15);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _expires - _time.GetUtcNow() > RefreshBefore)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - _time.GetUtcNow() > RefreshBefore)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget the cached token (the studio refused it).</summary>
    public void Invalidate(string refused)
    {
        if (_token == refused)
            _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio did not issue an access token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(23);
            _logger.LogWarning("Studio staff token issued, valid until {Expires:O}", _expires);
            return _token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            // Our credentials, not the caller's: never pass the provider's 4xx through.
            _logger.LogError("Studio refused the staff credentials with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio is not reachable with the configured credentials.", inner: ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new StudioException(504, "The studio did not answer in time.", inner: ex);
        }
        catch (SdkException ex)
        {
            throw new StudioException(503, "The studio is unavailable.", inner: ex);
        }
    }
}
