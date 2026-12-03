using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff token. The token lives about a day, so it is kept with its expiry, re-issued
/// (single-flight) shortly before it expires, and on demand when the studio system rejects it. The app
/// runs for weeks, so nothing here is ever "issued once".
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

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

    /// <summary>Returns a valid token. <paramref name="rejected"/> is a token the studio system just refused.</summary>
    public async Task<string> GetAsync(CancellationToken ct, string? rejected = null)
    {
        var current = _token;
        if (current is not null && current != rejected && DateTimeOffset.UtcNow < _expires - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Someone else may have refreshed while we waited.
            if (_token is not null && _token != rejected && DateTimeOffset.UtcNow < _expires - RefreshMargin)
                return _token;

            var s = _settings.CurrentValue;
            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SdkException)
            {
                _logger.LogError("Could not issue the studio staff token: {Error}", ex.GetType().Name);
                throw new StudioException(503, "The studio system's staff credentials were not accepted.",
                    StudioFailure.Unavailable, ex);
            }

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(503, "The studio system did not issue a staff token.", StudioFailure.Unavailable);

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogWarning("Studio staff token issued; valid until {Expires:o}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
