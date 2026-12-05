using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and caches the studio staff user token (valid ~24 h). The token is re-issued before it expires, single-flight,
/// and dropped when Mindbody rejects it, so a process that runs for weeks never needs a restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(15);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodyOptions> options, TimeProvider time,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _expires - RefreshBefore > _time.GetUtcNow()) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - RefreshBefore > _time.GetUtcNow()) return _token;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _options.SiteId!,
                    Body = new IssueRequest { Username = _options.Username, Password = _options.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(424, "studio_auth", "The studio could not be reached with its staff credentials.");

                _token = response.AccessToken;
                // Expires is UTC; fall back to a conservative 12 h when absent.
                _expires = response.Expires ?? _time.GetUtcNow().AddHours(12);
                return _token;
            }
            catch (StudioException) { throw; }
            catch (ApiException<IssueTokenError> ex)
            {
                _logger.LogError("Mindbody IssueToken refused with HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(424, "studio_auth", "The studio rejected the application's staff credentials.", inner: ex);
            }
            catch (ApiException ex)
            {
                _logger.LogError("Mindbody IssueToken failed with HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(424, "studio_auth", "The studio could not issue a staff token.", inner: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody API key is not usable");
                throw new StudioException(424, "studio_auth", "The studio API key is not usable.", inner: ex);
            }
            catch (SdkException ex)
            {
                _logger.LogWarning(ex, "Mindbody IssueToken did not complete");
                // An unexpired token (inside the refresh margin) is still better than nothing.
                if (_token is not null && _expires > _time.GetUtcNow()) return _token;
                throw new StudioException(424, "studio_unavailable", "The studio did not answer in time.", inner: ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget the token Mindbody rejected (only when it is still the cached one).</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }
}
