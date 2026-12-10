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
/// Owns the studio staff token: the SDK neither stores nor refreshes it. One token is shared by the process,
/// re-issued shortly before it expires (it lives 24 hours), so the app keeps working for weeks.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _expires - Margin > _time.GetUtcNow())
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - Margin > _time.GetUtcNow())
                return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a token the studio refused, so the next call issues a new one.</summary>
    public void Invalidate(string refused)
    {
        if (ReferenceEquals(_token, refused) || _token == refused)
            _token = null;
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
                throw new StudioException(503, "The studio is unavailable.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(12);
            return _token;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            // Our own credentials were refused or the studio failed: not the caller's fault.
            _logger.LogError("Studio token issuance failed with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(503, "The studio is unavailable.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Studio token issuance failed");
            throw new StudioException(503, "The studio is unavailable.", ex);
        }
    }
}
