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
/// Holds the staff user token. A token lives 24 hours and the process runs for weeks, so it is
/// reissued before it expires (single-flight) and dropped when the provider refuses it.
/// </summary>
public class StudioTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, TimeProvider time,
        ILogger<StudioTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    /// <param name="rejected">A token the provider just refused; it is not handed out again.</param>
    public async Task<string> GetAsync(CancellationToken ct, string? rejected = null)
    {
        var current = _token;
        if (current is not null && current != rejected && _time.GetUtcNow() < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            // another caller may have refreshed while we waited
            if (_token is not null && _token != rejected && _time.GetUtcNow() < _expires - RefreshMargin)
                return _token;

            var issued = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(issued.AccessToken))
                throw new StudioException(502, "The studio is temporarily unavailable.");

            _token = issued.AccessToken;
            _expires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Studio staff token issued, expires {Expires}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
