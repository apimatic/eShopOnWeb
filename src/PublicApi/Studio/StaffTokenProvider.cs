using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token every Mindbody call needs. Single-flight: concurrent callers that notice
/// expiry wait for one sign-in. All time comes from the injected TimeProvider, so a process that runs for weeks
/// renews (up to the provider's renewal cap) and then signs in again, without a restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan MinGapBetweenFailedSignIns = TimeSpan.FromSeconds(5);
    private const int MaxRenewals = 7;   // the provider allows 7 renewals per issued token

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;
    private DateTimeOffset _lastFailedSignIn = DateTimeOffset.MinValue;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Returns a usable token, refreshing it first when it is missing or close to expiry.</summary>
    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var snapshot = Volatile.Read(ref _token);
        if (snapshot is not null && _expires - _time.GetUtcNow() > RefreshBefore)
            return snapshot;

        await _gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token is not null && _expires - now > RefreshBefore)
                return _token;

            if (_token is not null && _renewals < MaxRenewals && _expires > now)
            {
                if (await TryRenewAsync(ct))
                    return _token!;
            }

            await SignInAsync(ct);
            return _token!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token, but only when it is still the one that failed.</summary>
    public void Invalidate(string failedToken)
    {
        _gate.Wait();
        try
        {
            if (_token == failedToken)
            {
                _token = null;
                _logger.LogWarning("Studio staff token was rejected by Mindbody; it will be re-issued.");
            }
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
            var result = await _client.UserToken.RenewToken(new RenewTokenRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = _token!,
            }, new RequestOptions { MaxRetries = 0 }, ct);

            string? token = null;
            DateTimeOffset? expires = null;
            foreach (var pair in result)
            {
                if (pair.Value.ValueKind != JsonValueKind.String)
                    continue;
                if (string.Equals(pair.Key, "AccessToken", StringComparison.OrdinalIgnoreCase))
                    token = pair.Value.GetString();
                else if (string.Equals(pair.Key, "Expires", StringComparison.OrdinalIgnoreCase) &&
                         DateTimeOffset.TryParse(pair.Value.GetString(), CultureInfo.InvariantCulture,
                             DateTimeStyles.AssumeUniversal, out var e))
                    expires = e;
            }

            if (string.IsNullOrWhiteSpace(token) || expires is null)
            {
                _logger.LogWarning("Mindbody token renewal answered with an unexpected shape; signing in again.");
                return false;
            }

            _token = token;
            _expires = expires.Value;
            _renewals++;
            _logger.LogInformation("Studio staff token renewed ({Renewals} of {Max}).", _renewals, MaxRenewals);
            return true;
        }
        catch (Exception ex) when (ex is SdkException or JsonException)
        {
            _logger.LogWarning(ex, "Mindbody token renewal failed; signing in again.");
            return false;
        }
    }

    private async Task SignInAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (now - _lastFailedSignIn < MinGapBetweenFailedSignIns)
            throw StudioException.Unavailable("The studio system is temporarily unavailable.");

        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken) || response.Expires is null)
                throw new InvalidOperationException("Mindbody issued a token without a value or an expiry.");

            _token = response.AccessToken;
            _expires = response.Expires.Value;
            _renewals = 0;
            _logger.LogInformation("Studio staff token issued; it expires at {Expires:o}.", _expires);
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _lastFailedSignIn = now;
            _logger.LogError("Mindbody refused the studio staff sign-in (HTTP {Status}). Check the Mindbody credentials.",
                (int)ex.StatusCode);
            throw StudioException.Unavailable("The studio system rejected the studio's credentials.", ex);
        }
        catch (Exception ex) when (ex is SdkException or InvalidOperationException)
        {
            _lastFailedSignIn = now;
            _logger.LogError(ex, "Mindbody staff sign-in failed.");
            throw StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
        }
    }
}
