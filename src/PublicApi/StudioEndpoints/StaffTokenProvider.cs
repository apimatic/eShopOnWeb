using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Owns the Mindbody staff user token. Tokens live 24 hours, so the app re-issues one before it expires (never only at startup);
/// that is what keeps a process running for weeks working. One refresh at a time; concurrent callers share it.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(15);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _expires - _time.GetUtcNow() > Margin) return token;
        await _lock.WaitAsync(ct);
        try
        {
            if (_token != null && _expires - _time.GetUtcNow() > Margin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Forget a token Mindbody rejected, unless another caller already replaced it.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw StudioException.Unavailable("The studio system did not issue an access token.");
            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Mindbody staff token issued, expires {Expires:o}", _expires);
            return _token;
        }
        catch (ApiException<MindbodyPublicApi.Errors.IssueTokenError> ex)
        {
            string? code = null;
            ex.Error.Match(onApiErrorResponseModel: m => code = m.Error?.Code, otherwise: _ => { });
            _logger.LogError("Mindbody token issue refused: HTTP {Status} {Code}", (int)ex.StatusCode, code);
            throw StudioException.Unavailable("The studio system rejected our credentials.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw StudioException.Unavailable("The studio system returned an unreadable response.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Mindbody token issue failed");
            throw StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
        }
    }
}
