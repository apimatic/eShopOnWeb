using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the staff user token every Mindbody call needs. Re-issued shortly before it expires (one refresh at a
/// time) and on demand when Mindbody rejects it, so the process keeps working for weeks.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Cached? _cached;

    private sealed record Cached(string Token, DateTimeOffset Expires);

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StaffTokenProvider> log)
    {
        _client = client; _settings = settings.Value; _log = log;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var c = _cached;
        if (c is not null && c.Expires - DateTimeOffset.UtcNow > Margin) return c.Token;
        return await RefreshAsync(c?.Token, ct);
    }

    /// <summary>Drop the token if it is still the cached one (Mindbody rejected it).</summary>
    public void Invalidate(string rejected)
    {
        var c = _cached;
        if (c is not null && c.Token == rejected) _cached = null;
    }

    private async Task<string> RefreshAsync(string? stale, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var c = _cached;
            if (c is not null && c.Token != stale && c.Expires - DateTimeOffset.UtcNow > Margin) return c.Token;
            var r = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrEmpty(r.AccessToken))
                throw new InvalidOperationException("Mindbody issued no access token.");
            var exp = r.Expires ?? DateTimeOffset.UtcNow.AddHours(12);
            _cached = new Cached(r.AccessToken!, exp);
            _log.LogInformation("Mindbody staff token issued, expires {Expires:u}", exp);
            return r.AccessToken!;
        }
        finally { _gate.Release(); }
    }
}
