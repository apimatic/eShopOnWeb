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
/// Holds the studio staff user token (it lives 24 hours) for a process that runs for weeks:
/// it is re-issued before it expires, by one caller at a time, and dropped when Mindbody rejects it.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromHours(2);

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

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _time.GetUtcNow() < _expires - RefreshMargin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _time.GetUtcNow() < _expires - RefreshMargin) return _token;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);

                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw new StudioException(503, "The studio service is unavailable.");

                _token = response.AccessToken;
                _expires = response.Expires ?? _time.GetUtcNow().AddHours(23);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (StudioException)
            {
                throw;
            }
            catch (Exception ex) when (ex is SdkException)
            {
                // A failed refresh keeps serving the cached token while it is still valid.
                var status = ex is ApiException api ? (int)api.StatusCode : 0;
                _logger.LogWarning("Studio staff token refresh failed ({Kind}, status {Status})", ex.GetType().Name, status);
                if (_token != null && _time.GetUtcNow() < _expires) return _token;
                throw new StudioException(503, "The studio service is unavailable.", ex);
            }
            return _token!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Mindbody rejected the token: the next call issues a new one.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }
}
