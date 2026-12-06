using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and caches the staff user token. The token is re-issued (never renewed) before it expires, so the
/// app keeps working for weeks without a restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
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
        if (IsFresh()) return _token!;
        await _gate.WaitAsync(ct);
        try
        {
            if (IsFresh()) return _token!;
            return await IssueAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Drops the cached token if it is still the one that was rejected.</summary>
    public void Invalidate(string rejected)
    {
        _gate.Wait();
        try { if (_token == rejected) _token = null; }
        finally { _gate.Release(); }
    }

    private bool IsFresh() => _token != null && _time.GetUtcNow() < _expires - RefreshMargin;

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0, Headers = StudioGateway.NoUserToken }, ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not issue an access token.");
            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Issued Mindbody staff token valid until {Expires}", _expires);
            return _token;
        }
        catch (MindbodyPublicApi.Core.Exceptions.ApiException ex)
        {
            _logger.LogError("Mindbody refused the staff credentials (HTTP {Status})", (int)ex.StatusCode);
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio rejected this service's credentials.", ex);
        }
        catch (MindbodyPublicApi.Core.Exceptions.SdkTimeoutException ex)
        {
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.", ex);
        }
        catch (MindbodyPublicApi.Core.Exceptions.SdkException ex)
        {
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is unreachable.", ex);
        }
    }
}
