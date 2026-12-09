using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TokenReq = MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token every Mindbody call carries. Tokens last 24 h and can be renewed up to 7 times;
/// the provider renews before expiry and re-issues when a renewal is not possible, so the process runs for weeks.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);
    private const int MaxRenewals = 7;

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token is null || _expires - now < RefreshMargin)
                await RefreshAsync(now, ct);
            return _token!;
        }
        finally { _gate.Release(); }
    }

    /// <summary>A call was refused as unauthenticated with <paramref name="rejected"/>: forget it so the next use issues a new one.</summary>
    public async Task InvalidateAsync(string rejected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == rejected) _token = null;
        }
        finally { _gate.Release(); }
    }

    private async Task RefreshAsync(DateTimeOffset now, CancellationToken ct)
    {
        var siteId = _settings.CurrentValue.SiteId!;
        if (_token is not null && _renewals < MaxRenewals && _expires > now)
        {
            try
            {
                var renewed = await _client.UserToken.RenewToken(
                    new TokenReq.RenewTokenRequest { SiteId = siteId, Authorization = _token }, cancellationToken: ct);
                if (renewed.TryGetValue("AccessToken", out var at) && at.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(at.GetString()))
                {
                    _token = at.GetString();
                    _expires = ReadExpiry(renewed, now);
                    _renewals++;
                    return;
                }
            }
            catch (Exception ex) when (ex is SdkException or JsonException)
            {
                _logger.LogWarning("Staff token renewal failed ({Type}); issuing a new token.", ex.GetType().Name);
            }
        }

        try
        {
            var s = _settings.CurrentValue;
            var issued = await _client.UserToken.IssueToken(new TokenReq.IssueTokenRequest
            {
                SiteId = siteId,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(issued.AccessToken))
                throw StudioException.Unavailable("The studio did not issue a staff token.", "studio_auth");
            _token = issued.AccessToken;
            _expires = issued.Expires ?? now.AddHours(24);
            _renewals = 0;
        }
        catch (SdkException ex)
        {
            _token = null;
            // never log the body or credentials
            _logger.LogError("Issuing the studio staff token failed: {Type}", ex.GetType().Name);
            throw StudioException.Unavailable("The studio is not available right now.", "studio_auth", ex);
        }
    }

    private static DateTimeOffset ReadExpiry(System.Collections.Generic.IReadOnlyDictionary<string, JsonElement> d, DateTimeOffset now)
    {
        foreach (var key in new[] { "Expiration", "Expires" })
            if (d.TryGetValue(key, out var e) && e.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(e.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var v))
                return v;
        return now.AddHours(24);
    }
}
