using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues, caches and re-issues the studio staff user token (it lives 24 hours). Single flight:
/// concurrent callers share one IssueToken. Always re-issued (never renewed), so weeks of uptime need no bookkeeping.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, TimeProvider time)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _expires - _time.GetUtcNow() > RefreshMargin)
            return current;
        return await IssueAsync(current, ct);
    }

    /// <summary>Drops <paramref name="rejected"/> (if still the cached one) and issues a new token.</summary>
    public Task<string> RenewAfterRejectionAsync(string rejected, CancellationToken ct) => IssueAsync(rejected, ct, force: true);

    private async Task<string> IssueAsync(string? seen, CancellationToken ct, bool force = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Someone else already replaced the token we saw: use theirs.
            if (_token is not null && _token != seen && _expires - _time.GetUtcNow() > RefreshMargin)
                return _token;
            if (!force && _token is not null && _expires - _time.GetUtcNow() > RefreshMargin)
                return _token;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new InvalidOperationException("The studio returned no access token.");
            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
