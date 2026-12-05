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
/// Holds the studio staff user token. Tokens last about a day and this process runs for weeks, so the token is
/// re-issued (single flight) shortly before it expires; nothing here is cached forever.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _expires - Margin)
        {
            return current;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - Margin)
            {
                return _token;
            }

            var issued = await IssueAsync(ct);
            _token = issued.token;
            _expires = issued.expires;
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token the provider refused, unless another caller already replaced it.</summary>
    public async Task InvalidateAsync(string refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == refused)
            {
                _token = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(string token, DateTimeOffset expires)> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
            {
                throw new StudioException(502, "The studio did not issue an access token.", "studio_unavailable");
            }

            var expires = response.Expires ?? _time.GetUtcNow() + FallbackLifetime;
            return (response.AccessToken, expires);
        }
        catch (StudioException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Studio token request was refused with status {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio rejected the application's credentials.", "studio_credentials_rejected", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new StudioException(504, "The studio did not answer in time.", "studio_timeout", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Studio token request failed");
            throw new StudioException(502, "The studio is unavailable.", "studio_unavailable", ex);
        }
    }
}
