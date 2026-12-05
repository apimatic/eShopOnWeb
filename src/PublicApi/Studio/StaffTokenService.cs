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
/// Holds the studio staff user token. Tokens expire (about a day), and the app runs for weeks, so a token is
/// re-issued shortly before it expires or when the studio rejects it. One caller issues; the others wait for it.
/// </summary>
public sealed class StaffTokenService
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(20);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record Current(string Token, DateTimeOffset ExpiresAt);
    private volatile Current? _current;
    private DateTimeOffset _failedUntil;

    public StaffTokenService(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenService> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (TryGetFresh(out var cached)) return cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (TryGetFresh(out cached)) return cached;

            if (_time.GetUtcNow() < _failedUntil)
            {
                throw new StudioException(503, "The studio system is temporarily unavailable.");
            }

            var settings = _settings.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = settings.SiteId!,
                    Body = new IssueRequest { Username = settings.Username, Password = settings.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.AccessToken))
                {
                    throw new InvalidOperationException("The studio system returned no access token.");
                }

                var current = new Current(response.AccessToken, response.Expires ?? _time.GetUtcNow().Add(FallbackLifetime));
                _current = current;
                return current.Token;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _failedUntil = _time.GetUtcNow().Add(FailureCooldown);
                _logger.LogError(ex, "Could not obtain the studio staff token ({Type})", ex.GetType().Name);
                throw new StudioException(503, "The studio system is temporarily unavailable.", false, ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets the token if it is still the one that was rejected.</summary>
    public void Invalidate(string rejected)
    {
        _gate.Wait();
        try
        {
            if (_current?.Token == rejected) _current = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool TryGetFresh(out string token)
    {
        var c = _current;
        if (c != null && _time.GetUtcNow() < c.ExpiresAt - RefreshMargin)
        {
            token = c.Token;
            return true;
        }

        token = string.Empty;
        return false;
    }
}
