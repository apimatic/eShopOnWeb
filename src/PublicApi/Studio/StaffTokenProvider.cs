using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the staff user token and issues a fresh one before it expires, so the app never needs a restart.
/// The token is never logged or persisted.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(15);
    private readonly MindbodyPublicApiClient _client;
    private readonly IOptions<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var tok = _token;
        if (tok is not null && _time.GetUtcNow() < _expires - RefreshMargin) return tok;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - RefreshMargin) return _token;
            return await IssueAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Drop the token if it is still the one that was refused.</summary>
    public void Invalidate(string refused)
    {
        if (_token == refused) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var s = _settings.Value;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, new RequestOptions { MaxRetries = 0 }, ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio did not issue a staff token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires}", _expires);
            return _token;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Mindbody IssueToken refused with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(503, "The studio service is unavailable (staff sign-in refused).", null, ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Mindbody IssueToken failed");
            throw new StudioException(503, "The studio service is unavailable.", null, ex);
        }
    }
}
