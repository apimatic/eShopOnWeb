using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the Mindbody staff user token. The token lives about a day, so it is re-issued before it expires
/// (and on a refusal) for as long as the process runs. Single-flight: concurrent callers share one IssueToken.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromHours(1);
    private const string UNAVAILABLE = "The studio is temporarily unavailable, try again later.";

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile string? _token;
    private DateTimeOffset _expiresAt;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider clock, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _clock.GetUtcNow() < _expiresAt - RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            current = _token;
            if (current is not null && _clock.GetUtcNow() < _expiresAt - RefreshMargin)
                return current;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget <paramref name="used"/> (a no-op when a newer token is already cached).</summary>
    public void Invalidate(string used)
    {
        if (string.Equals(_token, used, StringComparison.Ordinal))
        {
            _token = null;
            _logger.LogWarning("Mindbody staff token refused; it will be re-issued");
        }
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var settings = _settings.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = settings.SiteId!,
                Body = new IssueRequest { Username = settings.Username, Password = settings.Password },
            }, cancellationToken: ct);

            var token = response.AccessToken;
            if (string.IsNullOrWhiteSpace(token))
                throw StudioFailure.Unavailable(UNAVAILABLE);

            _expiresAt = response.Expires ?? _clock.GetUtcNow() + FallbackLifetime;
            _token = token;
            _logger.LogInformation("Mindbody staff token issued, expires {Expires:o}", _expiresAt);
            return token;
        }
        catch (ApiException<MindbodyPublicApi.Errors.IssueTokenError> ex)
        {
            // Our credentials were refused (or the provider failed): the shopper did nothing wrong.
            _logger.LogError("Mindbody IssueToken failed with status {Status}", (int)ex.StatusCode);
            throw StudioFailure.Unavailable(UNAVAILABLE, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Mindbody IssueToken returned an unreadable response ({Status})", (int)ex.StatusCode);
            throw StudioFailure.Unavailable(UNAVAILABLE, ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Mindbody IssueToken could not be completed");
            throw StudioFailure.Unavailable(UNAVAILABLE, ex);
        }
    }
}
