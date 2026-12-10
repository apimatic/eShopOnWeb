using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The staff user token the studio calls need. It is held in memory only and minted again shortly
/// before it expires (a token lives about a day and the app runs for weeks; renewals are capped by
/// Mindbody, so a fresh one is minted rather than renewed). Callers wait for one in-flight mint.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expires - Margin)
        {
            return current;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - Margin)
            {
                return _token;
            }

            var settings = _settings.CurrentValue;
            IssueResponse issued = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = settings.SiteId!,
                Body = new IssueRequest { Username = settings.Username, Password = settings.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(issued.AccessToken))
            {
                throw new StudioException(502, "The studio system did not issue a staff token.");
            }

            _token = issued.AccessToken;
            // Without an expiry, treat the token as short-lived rather than eternal.
            _expires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget <paramref name="rejected"/> (only if it is still the cached token).</summary>
    public void Invalidate(string rejected)
    {
        if (string.Equals(_token, rejected, StringComparison.Ordinal))
        {
            _token = null;
        }
    }
}
