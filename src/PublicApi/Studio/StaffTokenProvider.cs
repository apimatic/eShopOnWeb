using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token. The token lives 24 hours and the app runs for weeks, so it is
/// re-issued (never cached forever) shortly before it expires or when Mindbody refuses it.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - DateTimeOffset.UtcNow > RefreshMargin)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token if it is still the one that was refused.</summary>
    public async Task InvalidateAsync(string refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == refused) _token = null;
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
        }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new InvalidOperationException("Mindbody issued no access token.");

        _token = response.AccessToken;
        _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
        _logger.LogInformation("Issued a Mindbody staff token valid until {Expires:o}", _expires);
        return _token;
    }
}
