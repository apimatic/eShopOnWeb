using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token. It expires (about 24 h) so it is reissued before expiry; one refresh
/// is shared by all concurrent callers. Nothing is persisted, so a restart just issues a new one.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;
    private DateTimeOffset _lastFailure = DateTimeOffset.MinValue;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider clock,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _expires - _clock.GetUtcNow() > RefreshBefore) return token;
        return await RefreshAsync(null, ct);
    }

    /// <summary>Drops a token the provider refused (401/403), unless a newer one was already issued.</summary>
    public Task<string> ReissueAsync(string rejected, CancellationToken ct) => RefreshAsync(rejected, ct);

    private async Task<string> RefreshAsync(string? rejected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var current = _token;
            if (current is not null && current != rejected && _expires - _clock.GetUtcNow() > RefreshBefore)
                return current;   // another caller refreshed while we waited

            var now = _clock.GetUtcNow();
            if (now - _lastFailure < FailureBackoff)
                throw new StudioException(503, "The studio's staff credentials are not working right now. Try again later.");

            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new InvalidOperationException("Mindbody returned no access token.");

                _token = response.AccessToken;
                _expires = response.Expires ?? now.AddHours(23);
                _logger.LogInformation("Mindbody staff token issued; expires {Expires:o}", _expires);
                return _token;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                _lastFailure = _clock.GetUtcNow();
                _token = null;
                _logger.LogError("Mindbody staff token could not be issued ({Type})", ex.GetType().Name);
                throw new StudioException(503, "The studio's staff credentials are not working right now. Try again later.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
