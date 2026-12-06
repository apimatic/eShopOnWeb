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
/// Holds the studio staff token. A token lives 24 hours, and the app runs for weeks: it is re-issued shortly before
/// it expires (single flight), and dropped when the studio refuses it.
/// </summary>
public sealed class StudioTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, ILogger<StudioTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _expires - DateTimeOffset.UtcNow > RefreshMargin)
        {
            return token;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - DateTimeOffset.UtcNow > RefreshMargin)
            {
                return _token;
            }

            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token the studio refused (only if it is still the current one).</summary>
    public void Invalidate(string refused)
    {
        if (string.Equals(_token, refused, StringComparison.Ordinal))
        {
            _token = null;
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

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new StudioException(502, "The studio did not issue a staff token.");
            }

            _token = response.AccessToken;
            // Without an Expires, assume a short life so the next call asks again.
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            return _token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
        catch (Exception ex) when (ex is SdkException)
        {
            // Our own credentials or the studio's availability: never the caller's fault, and never echo details.
            var status = ex is ApiException api ? (int)api.StatusCode : 0;
            _logger.LogError(ex, "Studio staff token could not be issued (HTTP {Status}).", status);
            throw new StudioException(502, "The studio is unavailable.");
        }
    }
}
