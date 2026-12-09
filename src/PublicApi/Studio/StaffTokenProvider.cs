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
/// Holds the studio staff user token. A token lives 24 hours, so a new one is issued before it expires
/// (and again when the studio refuses it) instead of being renewed: the app runs for weeks.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger, TimeProvider? clock = null)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _expires - _clock.GetUtcNow() > RefreshMargin)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - _clock.GetUtcNow() > RefreshMargin)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token the studio refused (unless another caller already replaced it).</summary>
    public async Task<string> ReplaceAsync(string refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _token != refused)
                return _token;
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
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
        }, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new InvalidOperationException("The studio issued no access token.");

        _token = response.AccessToken;
        // Expires is documented as UTC; if it is missing assume a conservative hour.
        _expires = response.Expires ?? _clock.GetUtcNow().AddHours(1);
        _logger.LogInformation("Issued a studio staff token valid until {Expires:O}", _expires);
        return _token;
    }
}
