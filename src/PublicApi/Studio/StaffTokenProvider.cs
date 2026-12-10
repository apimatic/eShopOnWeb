using System;
using System.Text.Json;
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
/// Holds the staff user token every Mindbody call needs. A token lives 24 hours and may be renewed a limited number of
/// times, so it is renewed ahead of expiry, re-issued when renewal is exhausted or fails, and refreshed single-flight.
/// </summary>
public class StaffTokenProvider
{
    private const int MAX_RENEWALS = 7;
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile string? _token;
    private DateTimeOffset _expires;
    private int _renewals;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            // another caller may have refreshed while we waited
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;

            if (_token is not null && _renewals < MAX_RENEWALS && _time.GetUtcNow() < _expires)
            {
                if (await TryRenewAsync(ct))
                    return _token!;
            }
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token when Mindbody rejected it (revoked or expired early); only if it is still the one that was rejected.</summary>
    public async Task InvalidateAsync(string rejected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == rejected) _token = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> TryRenewAsync(CancellationToken ct)
    {
        try
        {
            var settings = _settings.CurrentValue;
            var response = await _client.UserToken.RenewToken(
                new RenewTokenRequest { SiteId = settings.SiteId!, Authorization = _token! }, cancellationToken: ct);

            if (response.TryGetValue("AccessToken", out var t) && t.ValueKind == JsonValueKind.String &&
                response.TryGetValue("Expiration", out var e) && e.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(e.GetString(), out var expiry))
            {
                _token = t.GetString();
                _expires = expiry;
                _renewals++;
                _logger.LogInformation("Mindbody staff token renewed ({Renewals}/{Max}); expires {Expires:O}", _renewals, MAX_RENEWALS, _expires);
                return true;
            }
            _logger.LogWarning("Mindbody staff token renewal returned an unreadable answer; issuing a new token");
            return false;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Mindbody staff token renewal failed ({Type}); issuing a new token", ex.GetType().Name);
            return false;
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var settings = _settings.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = settings.SiteId!,
                Body = new IssueRequest { Username = settings.Username, Password = settings.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new MindbodyCallException(502, "mindbody_auth", "The studio system did not issue an access token.", false, null);

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(23);
            _renewals = 0;
            _logger.LogInformation("Mindbody staff token issued; expires {Expires:O}", _expires);
            return _token;
        }
        catch (MindbodyCallException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Mindbody staff token could not be issued: HTTP {Status}", (int)ex.StatusCode);
            throw new MindbodyCallException(502, "mindbody_auth", "The studio system refused the integration's staff login.", false, (int)ex.StatusCode, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new MindbodyCallException(504, "mindbody_timeout", "The studio system did not answer in time.", false, null, ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Mindbody staff token could not be issued");
            throw new MindbodyCallException(502, "mindbody_unavailable", "The studio system is unavailable.", false, null, ex);
        }
    }
}
