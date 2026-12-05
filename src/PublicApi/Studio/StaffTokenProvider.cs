using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the staff user token every call needs. The token lives 24 h and the app runs for weeks, so it is
/// re-issued (single flight) shortly before it expires and when the provider refuses it.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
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
        if (current is not null && _time.GetUtcNow() < _expires - Margin) return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - Margin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-issues after the provider refused <paramref name="refused"/> (unless someone already did).</summary>
    public async Task<string> RefreshAsync(string refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _token != refused && _time.GetUtcNow() < _expires - Margin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = _settings.SiteId!,
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
        }, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new StudioException(424, "The studio did not issue an access token.");

        _token = response.AccessToken;
        _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
        return _token;
    }
}
