using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff user token. It is issued on demand, cached until shortly before it
/// expires, re-issued (never renewed) when it is about to expire or was rejected, and issued by one
/// caller at a time. The app runs for weeks, so nothing here is ever "once at startup".
/// </summary>
public class StudioTokenProvider
{
    private static readonly TimeSpan MaxMargin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;
    private DateTimeOffset _issuedAt;

    public StudioTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<StudioTokenProvider> logger, TimeProvider? clock = null)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private bool IsFresh()
    {
        if (_token is null) return false;
        var now = _clock.GetUtcNow();
        var margin = TimeSpan.FromTicks(Math.Min(MaxMargin.Ticks, (_expires - _issuedAt).Ticks / 2));
        return _expires - now > margin;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (IsFresh()) return _token!;

        await _gate.WaitAsync(ct);
        try
        {
            if (IsFresh()) return _token!;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token if it is still the one that was rejected.</summary>
    public async Task InvalidateAsync(string rejectedToken, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == rejectedToken) _token = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio service is temporarily unavailable.");

            var now = _clock.GetUtcNow();
            _token = response.AccessToken;
            _issuedAt = now;
            _expires = response.Expires ?? now.AddHours(1);
            _logger.LogInformation("Studio staff token issued; it expires at {Expires:O}", _expires);
            return _token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            // Our own credentials were refused or the body was unreadable: not the caller's fault.
            _logger.LogError("Studio staff token request failed with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Studio staff token request failed");
            throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
        }
    }
}
