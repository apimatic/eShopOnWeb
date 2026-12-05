using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues and caches the staff user token. The token lives 24 hours and this process runs for weeks, so the token is
/// re-issued (single flight) shortly before it expires, or when a call shows it was refused. Username and password are
/// read from the settings at issue time; nothing is logged but the expiry.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromHours(1);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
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

    public async Task<string> GetAsync(CancellationToken ct, string? refused = null)
    {
        var current = _token;
        if (current is not null && current != refused && _expires - DateTimeOffset.UtcNow > Margin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            // another request may have renewed it while this one waited
            if (_token is not null && _token != refused && _expires - DateTimeOffset.UtcNow > Margin)
                return _token;

            var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(503, "The studio service did not issue a staff token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(24);
            _logger.LogInformation("Mindbody staff token issued, expires {Expires:o}", _expires);
            return _token;
        }
        catch (ApiException<MindbodyPublicApi.Errors.IssueTokenError> ex)
        {
            // 403 StaffMemberNotFound (and any refusal) is a credential problem: never retried with the same credentials.
            _logger.LogError("Mindbody token issue refused with {Status}", (int)ex.StatusCode);
            throw new StudioException(503, "The studio service is unavailable (staff credentials were refused).", ex);
        }
        finally
        {
            _gate.Release();
        }
    }
}
