using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the staff user token Mindbody wants on every call. Tokens last 24 h, so a process that runs for
/// weeks must get a new one: it is replaced shortly before it expires, and dropped when Mindbody rejects it.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger, TimeProvider time)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current != null && _time.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);   // single flight: one issue for every waiting request
        try
        {
            if (_token != null && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;

            var s = _settings.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new()
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "The studio service did not issue an access token.");

                _token = response.AccessToken;
                _expires = response.Expires ?? _time.GetUtcNow().AddHours(23);
                _logger.LogInformation("Mindbody staff token issued, expires {Expires}", _expires);
                return _token;
            }
            catch (ApiException ex)   // typed IssueTokenError or an unreadable body — our credentials, not the caller's fault
            {
                _logger.LogError("Mindbody refused to issue a staff token: HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(502, "The studio service is unavailable.", inner: ex);
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Mindbody staff token request failed");
                throw new StudioException(502, "The studio service is unavailable.", inner: ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Mindbody rejected, unless a newer one has replaced it already.</summary>
    public void Invalidate(string rejected)
    {
        if (ReferenceEquals(_token, rejected) || _token == rejected)
            _token = null;
    }
}
