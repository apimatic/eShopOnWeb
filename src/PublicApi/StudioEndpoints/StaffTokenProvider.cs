using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token (issued from <c>Mindbody:Username</c>/<c>Mindbody:Password</c>) and re-issues it
/// before it expires, so the app keeps working for weeks without a restart. Concurrent callers share one issue call.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _expires - DateTimeOffset.UtcNow > Margin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - DateTimeOffset.UtcNow > Margin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token the provider refused so the next call issues a new one.</summary>
    public async Task InvalidateAsync(string rejected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == rejected) { _token = null; }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new RequestOptions { MaxRetries = 1 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
            {
                throw new StudioException(502, "The studio service did not issue a staff token.");
            }

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddMinutes(30);
            _logger.LogInformation("Studio staff token issued, valid until {Expires:O}", _expires);
            return _token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Studio staff token could not be issued: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio service refused the app's staff credentials.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Studio staff token could not be issued");
            throw new StudioException(502, "The studio service is unavailable.", ex);
        }
    }
}
