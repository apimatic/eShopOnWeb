using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the one staff user token the app acts with. The token lives about 24 hours and can be renewed up to
/// 7 times, so a process that runs for weeks renews it before it expires and issues a new one when renewals
/// are used up or the provider rejects it. One issue/renew is in flight at a time.
/// </summary>
public sealed class StaffTokenService
{
    private const int MaxRenewals = 7;
    private static readonly TimeSpan RenewWhenLeft = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;

    public StaffTokenService(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenService> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public string SiteId => _settings.CurrentValue.SiteId!;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token != null && _expires - now > RenewWhenLeft) return _token;

            if (_token != null && _expires > now && _renewals < MaxRenewals && await TryRenewAsync(ct))
                return _token!;

            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The provider rejected this token: forget it so the next call issues a new one.</summary>
    public async Task InvalidateAsync(string rejected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == rejected) { _token = null; _renewals = 0; }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var s = _settings.CurrentValue;
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = s.SiteId!,
            Body = new IssueRequest { Username = s.Username, Password = s.Password }
        }, cancellationToken: ct);

        if (string.IsNullOrEmpty(response.AccessToken))
            throw new InvalidOperationException("The studio system issued no access token.");

        _token = response.AccessToken;
        _expires = response.Expires ?? _time.GetUtcNow().AddHours(23);
        _renewals = 0;
        _logger.LogInformation("Issued a studio staff token, valid until {Expires}", _expires);
        return _token;
    }

    private async Task<bool> TryRenewAsync(CancellationToken ct)
    {
        try
        {
            var body = await _client.UserToken.RenewToken(new RenewTokenRequest
            {
                SiteId = _settings.CurrentValue.SiteId!,
                Authorization = _token!
            }, cancellationToken: ct);

            var map = new Dictionary<string, JsonElement>(body, StringComparer.OrdinalIgnoreCase);
            if (map.TryGetValue("AccessToken", out var t) && t.ValueKind == JsonValueKind.String
                && map.TryGetValue("Expiration", out var e) && e.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(e.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var expires))
            {
                _token = t.GetString();
                _expires = expires;
                _renewals++;
                _logger.LogInformation("Renewed the studio staff token ({Renewals} of {Max}), valid until {Expires}",
                    _renewals, MaxRenewals, _expires);
                return true;
            }

            _logger.LogWarning("Studio token renewal answered without the expected members; issuing a new token");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Studio token renewal failed; issuing a new token");
            return false;
        }
    }
}
