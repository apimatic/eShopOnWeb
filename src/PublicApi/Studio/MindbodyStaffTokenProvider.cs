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
/// Issues and caches the staff user token. The process runs for weeks: the token is re-issued
/// (never renewed - renewals are capped) shortly before it expires, and when Mindbody rejects it.
/// Username/Password/SiteId are read from the options monitor on every issue, so a rotated
/// credential applies without a restart where the configuration source reloads.
/// </summary>
public sealed class MindbodyStaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyStaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public MindbodyStaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<MindbodyStaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var t = _token;
        if (t is not null && _time.GetUtcNow() < _expires - RefreshMargin) return t;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin) return _token;
            await IssueAsync(ct);
            return _token!;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Drop the token Mindbody refused (only if nobody has already replaced it).</summary>
    public void Invalidate(string rejected)
    {
        if (ReferenceEquals(_token, rejected) || _token == rejected) _token = null;
    }

    private async Task IssueAsync(CancellationToken ct)
    {
        var s = _settings.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(502, "The studio did not issue a staff token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Mindbody staff token issued, expires {Expires}", _expires);
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _logger.LogError("Mindbody rejected the staff credentials (HTTP {Status})", (int)ex.StatusCode);
            throw new StudioException(502, "The studio rejected this service's credentials.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new StudioException(502, "The studio returned an unreadable response.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new StudioException(504, "The studio did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new StudioException(502, "Studio API credentials are not configured.", ex);
        }
    }
}
