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
/// Holds the studio staff user token. The app runs for weeks, so the token is issued lazily, reissued before it
/// expires (or after Mindbody refuses it) and shared by every caller through one single-flight gate.
/// </summary>
public sealed class StaffTokenService
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenService(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, ILogger<StaffTokenService> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _expires - _time.GetUtcNow() > RefreshMargin) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - _time.GetUtcNow() > RefreshMargin) return _token;
            return await IssueAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Drop a token Mindbody refused (only if it is still the cached one).</summary>
    public void Invalidate(string refused)
    {
        if (ReferenceEquals(_token, refused) || _token == refused) _token = null;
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

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw StudioException.Unavailable("The studio service did not issue a token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            return _token;
        }
        catch (ApiException<IssueTokenError> ex)
        {
            // OUR credentials are refused: not the caller's fault and not fixable by them.
            _logger.LogError("Mindbody refused the staff credentials (HTTP {Status}).", (int)ex.StatusCode);
            throw StudioException.Unavailable("The studio service is temporarily unavailable.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Mindbody token response could not be read (HTTP {Status}).", (int)ex.StatusCode);
            throw StudioException.Unavailable("The studio service is temporarily unavailable.", ex);
        }
        catch (SdkException ex) when (ex is not ApiException)
        {
            _logger.LogWarning("Mindbody token request failed: {Type}", ex.GetType().Name);
            throw StudioException.Unavailable("The studio service is temporarily unavailable.", ex);
        }
    }
}
