using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token for the whole process lifetime. The token is renewed before it lapses
/// (a token can be renewed only a limited number of times) and issued anew when it cannot be renewed or was
/// rejected, so the application keeps working for weeks without a restart.
/// All state changes are single-flight.
/// </summary>
public sealed class StaffTokenProvider
{
    // Mindbody allows a limited number of renewals per issued token (each adds 24 hours); stay below it.
    private const int MaxRenewals = 6;
    private static readonly TimeSpan RenewMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinUsable = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token is not null && _expires - now > RenewMargin)
                return _token;

            if (_token is not null && _renewals < MaxRenewals && _expires - now > MinUsable)
            {
                if (await TryRenewAsync(now, ct))
                    return _token!;
            }

            await IssueAsync(ct);
            return _token!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token the studio rejected (only if it is still the current one).</summary>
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

    private async Task<bool> TryRenewAsync(DateTimeOffset now, CancellationToken ct)
    {
        var site = _options.CurrentValue.SiteId!;
        try
        {
            var response = await _client.UserToken.RenewToken(
                new RenewTokenRequest { SiteId = site, Authorization = _token! }, cancellationToken: ct);
            string? token = null;
            DateTimeOffset? expires = null;
            if (response.TryGetValue("AccessToken", out var t) && t.ValueKind == JsonValueKind.String)
                token = t.GetString();
            if (response.TryGetValue("Expires", out var e) && e.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(e.GetString(), out var parsed))
                expires = parsed;

            if (string.IsNullOrWhiteSpace(token))
                return false;

            _token = token;
            _expires = expires ?? _expires + DefaultLifetime;
            _renewals++;
            _logger.LogInformation("Studio staff token renewed ({Renewals} renewals so far)", _renewals);
            return true;
        }
        catch (Exception ex) when (ex is SdkException or JsonException)
        {
            _logger.LogWarning("Studio staff token renewal failed ({Type}); issuing a new token", ex.GetType().Name);
            return false;
        }
    }

    private async Task IssueAsync(CancellationToken ct)
    {
        var o = _options.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = o.SiteId!,
                Body = new IssueRequest { Username = o.Username, Password = o.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio service is temporarily unavailable.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow() + DefaultLifetime;
            _renewals = 0;
            _logger.LogInformation("Studio staff token issued");
        }
        catch (StudioException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            // Our own credentials or the studio are at fault, never the caller.
            _logger.LogError("Studio staff token could not be issued: {Type} {Status}", ex.GetType().Name,
                (ex as ApiException)?.StatusCode);
            throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
        }
    }
}
