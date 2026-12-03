using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Owns the Mindbody staff token. A token lives 24 hours; this provider issues a new one shortly before it
/// expires (single flight), so the app keeps working for weeks without a restart. Credentials are read from the
/// options monitor at every issue, so rotated credentials apply at the next refresh.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private DateTimeOffset _lastFailure = DateTimeOffset.MinValue;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options,
        ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public string SiteId => _options.CurrentValue.SiteId!;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;

            if (_time.GetUtcNow() - _lastFailure < FailureBackoff)
                throw new StudioException(503, "The studio system is temporarily unavailable.");

            try
            {
                var o = _options.CurrentValue;
                var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = o.SiteId!,
                    Body = new MindbodyPublicApi.Models.IssueRequest { Username = o.Username, Password = o.Password },
                }, new RequestOptions { MaxRetries = 0 }, ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw new InvalidOperationException("Mindbody returned no access token.");

                _token = response.AccessToken;
                _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Mindbody staff token issued, expires {Expires}", _expires);
                return _token;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (StudioException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastFailure = _time.GetUtcNow();
                _logger.LogError(ex, "Issuing the Mindbody staff token failed ({Type})", ex.GetType().Name);
                // Our own credentials or connectivity: not something the caller can fix.
                throw new StudioException(503, "The studio system is temporarily unavailable.", false, ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget the token that was just refused, if it is still the current one.</summary>
    public void Invalidate(string refused)
    {
        if (string.Equals(_token, refused, StringComparison.Ordinal))
        {
            _token = null;
        }
    }
}
