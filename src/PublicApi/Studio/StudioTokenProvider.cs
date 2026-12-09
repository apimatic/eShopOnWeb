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
/// Holds the one staff user token every Mindbody call needs. The token lives for about a day, so a
/// process that runs for weeks issues a fresh one before the old one runs out (and again after a refusal).
/// </summary>
public class StudioTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromHours(2);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private DateTimeOffset _failedUntil;
    private string? _failure;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options,
        TimeProvider clock, ILogger<StudioTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _clock = clock;
        _logger = logger;
    }

    /// <param name="ct">Cancels the wait for a token.</param>
    /// <param name="rejectedToken">A token Mindbody just refused; forces a new one to be issued.</param>
    public async Task<string> GetAsync(CancellationToken ct, string? rejectedToken = null)
    {
        if (IsFresh(rejectedToken, out var cached)) return cached!;

        await _gate.WaitAsync(ct);
        try
        {
            // another caller may have refreshed while we waited (single flight)
            if (IsFresh(rejectedToken, out cached)) return cached!;

            var now = _clock.GetUtcNow();
            if (now < _failedUntil)
                throw StudioException.Unavailable(_failure ?? "The studio system is temporarily unavailable.");

            var o = _options.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = o.SiteId!,
                    Body = new IssueRequest { Username = o.Username, Password = o.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new InvalidOperationException("Mindbody issued an empty token.");

                _token = response.AccessToken;
                _expires = response.Expires ?? now.AddHours(20);
                _logger.LogInformation("Mindbody staff token issued; valid until {Expires:O}", _expires);
                return _token;
            }
            catch (ApiException ex)
            {
                // never retried with the same wrong credentials in a loop
                throw Fail($"The studio system rejected our credentials (HTTP {(int)ex.StatusCode}).", ex);
            }
            catch (SdkException ex)
            {
                throw Fail("The studio system could not be reached to sign in.", ex);
            }
            catch (InvalidOperationException ex)
            {
                throw Fail("The studio system did not issue a token.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsFresh(string? rejectedToken, out string? token)
    {
        token = _token;
        if (token is null) return false;
        if (rejectedToken is not null && rejectedToken == token) return false;
        return _clock.GetUtcNow() + RefreshMargin < _expires;
    }

    private StudioException Fail(string reason, Exception ex)
    {
        _failure = reason;
        _failedUntil = _clock.GetUtcNow() + FailureBackoff;
        _token = null;
        _logger.LogError(ex, "Mindbody token issue failed: {Reason}", reason);
        return StudioException.Unavailable(reason, ex);
    }
}
