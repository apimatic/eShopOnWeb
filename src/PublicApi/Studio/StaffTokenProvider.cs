using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token. A token lives 24 hours, so a new one is issued well before expiry
/// (one issue at a time) and when a call is refused for authorization the cached one is dropped.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromHours(2);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time;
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

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var cached = _token;
        if (cached != null && _expires - _time.GetUtcNow() > RefreshMargin) return cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _expires - _time.GetUtcNow() > RefreshMargin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token the caller was refused with, unless another caller already replaced it.</summary>
    public void Invalidate(string refusedToken)
    {
        if (string.Equals(_token, refusedToken, StringComparison.Ordinal))
        {
            _token = null;
        }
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
            },
            new RequestOptions { Timeout = TimeSpan.FromSeconds(8), MaxRetries = 0 },
            ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio system did not return an access token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(23);
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires:O}", _expires);
            return _token;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Mindbody refused the staff login (HTTP {Status})", (int)ex.StatusCode);
            throw new StudioException(502, "The studio system refused the studio's login.");
        }
        catch (SdkException ex) when (ex is not ApiException)
        {
            _logger.LogError(ex, "Could not reach Mindbody to issue a staff token");
            throw new StudioException(502, "The studio system could not be reached.", ex);
        }
    }
}
