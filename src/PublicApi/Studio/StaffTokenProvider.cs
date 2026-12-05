using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token. The token lives 24 hours, so it is issued from the configured user name and
/// password, cached, and issued again shortly before it expires (or when Mindbody rejects it). The app runs for
/// weeks, so this never hands out a token past its expiry.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _time.GetUtcNow() < _expires - RefreshMargin)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token Mindbody rejected (unless a newer one has been issued meanwhile).</summary>
    public void Invalidate(string rejected)
    {
        if (string.Equals(_token, rejected, StringComparison.Ordinal))
            _token = null;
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
                throw new StudioProviderException(null, null, null, false);

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Studio staff token issued; expires {Expires:u}", _expires);
            return _token;
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Issuing the studio staff token failed");
            // Our own credentials are at fault, never the caller's request: no provider status is carried.
            throw new StudioProviderException(null, (ex as ApiException)?.StatusCode.ToString(), null, false, ex);
        }
    }
}
