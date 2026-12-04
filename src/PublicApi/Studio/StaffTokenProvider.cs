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
/// Holds the staff user token. It is issued on first use and issued again (never renewed) before it expires, so a process
/// that runs for weeks keeps working. Refresh is single-flight.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan DefaultLife = TimeSpan.FromHours(12);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _refreshAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, Microsoft.Extensions.Options.IOptions<MindbodySettings> settings, TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct, string? rejectedToken = null)
    {
        var current = _token;
        if (current is not null && rejectedToken is null && _time.GetUtcNow() < _refreshAt)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while we waited.
            if (_token is not null && _token != rejectedToken && _time.GetUtcNow() < _refreshAt)
                return _token;

            IssueResponse issued;
            try
            {
                issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError("Mindbody staff token could not be issued: {Error}", ex.GetType().Name);
                throw StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
            }

            if (string.IsNullOrEmpty(issued.AccessToken))
                throw StudioException.Unavailable("The studio system is temporarily unavailable.");

            var now = _time.GetUtcNow();
            var life = issued.Expires is { } exp ? exp - now : DefaultLife;
            var margin = life > RefreshMargin * 2 ? RefreshMargin : life / 4;
            _token = issued.AccessToken;
            _refreshAt = now + life - margin;
            _logger.LogInformation("Mindbody staff token issued; refresh due {RefreshAt:O}", _refreshAt);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
