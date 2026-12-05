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
/// Holds the studio staff user token. A token lives 24 hours, so a process that runs for weeks must obtain a
/// new one before the old one expires; a single caller does so at a time, the others wait for it.
/// Credentials are read from the options monitor on every issue, so a rotated password is picked up without restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;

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
        var token = _token;
        if (token != null && _time.GetUtcNow() < _expires - RefreshMargin)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops <paramref name="rejected"/> if it is still the current token, so the next caller issues a new one.</summary>
    public void Invalidate(string rejected)
    {
        if (ReferenceEquals(_token, rejected) || _token == rejected)
        {
            _token = null;
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var settings = _settings.CurrentValue;
        var response = await _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = settings.SiteId!,
            Body = new IssueRequest { Username = settings.Username, Password = settings.Password },
        }, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new StudioException(System.Net.HttpStatusCode.BadGateway, "The studio did not issue a staff token.");

        _expires = response.Expires ?? _time.GetUtcNow() + FallbackLifetime;
        _token = response.AccessToken;
        _logger.LogInformation("Issued a studio staff token valid until {Expires:o}", _expires);
        return _token;
    }
}
