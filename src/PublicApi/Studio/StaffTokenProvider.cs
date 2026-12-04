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
/// Issues and holds the staff user token every staff-side call needs. The token lives 24 h; it is reissued
/// (never renewed) when close to expiry, or after the studio refuses it. Username and password are read from the
/// live configuration at every issue, so a rotated password needs no restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);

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

    /// <summary>Value for the <c>Authorization</c> header member (the token exactly as issued; verified against the sandbox).</summary>
    public async Task<string> GetAsync(CancellationToken ct, string? rejected = null)
    {
        var token = _token;
        if (token is not null && token != rejected && _time.GetUtcNow() + Margin < _expires)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            token = _token;
            if (token is not null && token != rejected && _time.GetUtcNow() + Margin < _expires)
                return token; // another caller refreshed while we waited (single flight)

            var s = _settings.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "The studio service did not issue an access token.");

                _token = response.AccessToken;
                _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogWarning("Studio staff token issued");
                return _token;
            }
            catch (ApiException ex)
            {
                // our own credentials are refused (or the answer is unreadable): the caller did nothing wrong.
                _logger.LogError("Studio staff token refused, status {Status}", (int)ex.StatusCode);
                throw new StudioException(502, "The studio service is unavailable.", ex);
            }
            catch (SdkException ex) when (ex is not ApiException)
            {
                _logger.LogError("Studio staff token request failed: {Kind}", ex.GetType().Name);
                throw new StudioException(ex is SdkTimeoutException ? 504 : 502, "The studio service is unavailable.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
