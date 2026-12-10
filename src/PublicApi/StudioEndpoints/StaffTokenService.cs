using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the staff user token every Mindbody business call carries. The token lives 24 hours, so it is
/// re-issued (single flight) when it is about to expire and once after the provider refuses it,
/// which keeps a weeks-long process working. Username/password are read at each issue, so a rotated
/// password is picked up without a restart.
/// </summary>
public sealed class StaffTokenService
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenService(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, TimeProvider clock)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
    }

    /// <param name="rejected">The token the provider just refused; it is replaced unless another caller already did.</param>
    public async Task<string> GetAsync(CancellationToken ct, string? rejected = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var stale = _token is null
                        || _expires - RenewBefore <= _clock.GetUtcNow()
                        || (rejected is not null && rejected == _token);
            if (!stale) return _token!;

            var s = _settings.CurrentValue;
            // IssueToken is a POST: the SDK may resend it on 408/425/429/503 only; no write is at stake.
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, new RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio did not issue a staff token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _clock.GetUtcNow().AddHours(23);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
