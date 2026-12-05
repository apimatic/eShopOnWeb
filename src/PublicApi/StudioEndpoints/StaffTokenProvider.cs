using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues and caches the studio staff user token. The token is short-lived, so it is re-issued before it
/// expires; the app therefore keeps working for weeks without a restart.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed record Cached(string Token, DateTimeOffset Expires);
    private volatile Cached? _cached;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var c = _cached;
        if (IsFresh(c)) return c!.Token;

        await _gate.WaitAsync(ct);
        try
        {
            c = _cached;
            if (IsFresh(c)) return c!.Token;

            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
                }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 1 }, ct);
            }
            catch (SdkException ex)
            {
                _logger.LogError("Could not issue a studio staff token: {Error}", ex.GetType().Name);
                throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
            }

            if (string.IsNullOrWhiteSpace(response.AccessToken))
            {
                throw new StudioException(503, "The studio service is temporarily unavailable.");
            }

            _cached = new Cached(response.AccessToken, response.Expires ?? DateTimeOffset.UtcNow.AddHours(1));
            return response.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token when the studio rejected it.</summary>
    public void Invalidate(string rejected)
    {
        var c = _cached;
        if (c != null && c.Token == rejected) _cached = null;
    }

    private static bool IsFresh(Cached? c) => c != null && c.Expires - DateTimeOffset.UtcNow > RefreshMargin;
}
