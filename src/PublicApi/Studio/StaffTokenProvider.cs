using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// One process-wide studio staff token. Issued with the configured credentials, renewed before it expires
/// (24h each, at most 7 renewals), re-issued when renewals run out or fail. Held in memory only.
/// </summary>
public sealed class StaffTokenProvider
{
    private const int MAX_RENEWALS = 7;
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan IssueBackoff = TimeSpan.FromSeconds(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;
    private DateTimeOffset _issueBlockedUntil;
    private string? _lastIssueFailure;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider clock,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Drop the cached token (the provider refused it); the next caller issues a fresh one.</summary>
    public async Task InvalidateAsync(string rejectedToken, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == rejectedToken)
            {
                _token = null;
                _renewals = 0;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var current = _token;
        if (current is not null && _expires - now > RefreshWindow) return current;

        await _gate.WaitAsync(ct);
        try
        {
            now = _clock.GetUtcNow();
            if (_token is not null && _expires - now > RefreshWindow) return _token;

            if (_token is not null && _renewals < MAX_RENEWALS && _expires > now)
            {
                if (await TryRenewAsync(ct)) return _token!;
            }
            await IssueAsync(ct);
            return _token!;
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
            var reply = await _client.UserToken.RenewToken(new RenewTokenRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = _token!
            }, cancellationToken: ct);

            var expires = ReadExpires(reply, out var newToken);
            if (expires is null || expires <= _clock.GetUtcNow()) return false; // unreadable: re-issue, never guess
            if (!string.IsNullOrWhiteSpace(newToken)) _token = newToken;
            _expires = expires.Value;
            _renewals++;
            return true;
        }
        catch (Exception ex) when (ex is SdkException or JsonException)
        {
            _logger.LogWarning("Studio staff token renewal failed ({Kind}); issuing a new token", ex.GetType().Name);
            return false;
        }
    }

    private static DateTimeOffset? ReadExpires(IReadOnlyDictionary<string, JsonElement> reply, out string? token)
    {
        token = null;
        DateTimeOffset? expires = null;
        foreach (var (key, value) in reply)
        {
            if (value.ValueKind != JsonValueKind.String) continue;
            if ((key.Equals("Expiration", StringComparison.OrdinalIgnoreCase) || key.Equals("Expires", StringComparison.OrdinalIgnoreCase))
                && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e))
                expires = e;
            else if (key.Equals("AccessToken", StringComparison.OrdinalIgnoreCase))
                token = value.GetString();
        }
        return expires;
    }

    private async Task IssueAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (now < _issueBlockedUntil)
            throw new StudioException(503, _lastIssueFailure ?? "The studio system is not available right now.");
        try
        {
            var issued = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(issued.AccessToken) || issued.Expires is null)
                throw new StudioException(503, "The studio system returned no usable token.");
            _token = issued.AccessToken; // sent bare: a "Bearer " prefix is refused by the sandbox
            _expires = issued.Expires.Value;
            _renewals = 0;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            // Bad credentials are an operator problem; do not hot-loop on them.
            _issueBlockedUntil = now + IssueBackoff;
            _lastIssueFailure = "The studio system rejected this application's credentials.";
            _logger.LogError("Studio staff token could not be issued (HTTP {Status})", (int)ex.StatusCode);
            throw new StudioException(503, _lastIssueFailure);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            _logger.LogError("Studio staff token could not be issued ({Kind})", ex.GetType().Name);
            throw new StudioException(503, "The studio system is not reachable right now.");
        }
    }
}
