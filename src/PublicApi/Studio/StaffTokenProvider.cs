using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token. It is issued on first use and issued again shortly before it
/// expires (or when the studio refuses it), so the app keeps working for weeks without a restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider time,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _time.GetUtcNow() + RefreshMargin < _expires)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while this one waited: share one issue.
            if (_token is not null && _time.GetUtcNow() + RefreshMargin < _expires)
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets a token the studio refused, so the next call issues a new one.</summary>
    public void Invalidate(string refused)
    {
        if (string.Equals(_token, refused, StringComparison.Ordinal))
            _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(502, "The studio is unavailable right now.", "TokenMissing");

            _token = response.AccessToken;
            // Expires is an instant with its offset ("...Z"); fall back to a short life when absent.
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Studio staff token issued; valid until {Expires:o}", _expires);
            return _token;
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
            _logger.LogError("Studio staff token was refused with status {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio is unavailable right now.", "TokenRefused");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Studio staff token could not be issued");
            throw new StudioException(502, "The studio is unavailable right now.", "TokenUnavailable");
        }
    }
}
