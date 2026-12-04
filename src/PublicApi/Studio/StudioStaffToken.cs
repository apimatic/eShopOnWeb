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
/// Holds the studio staff user token (24h lifetime). It is never captured for the life of the process:
/// it is re-issued shortly before it expires and whenever Mindbody rejects it, so the app keeps working for weeks.
/// </summary>
public sealed class StudioStaffToken
{
    private static readonly TimeSpan RenewMargin = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StudioStaffToken> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StudioStaffToken(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options,
        ILogger<StudioStaffToken> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _expires - RenewMargin)
            return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expires - RenewMargin)
                return _token;

            var opts = _options.CurrentValue;
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = opts.SiteId!,
                Body = new IssueRequest { Username = opts.Username, Password = opts.Password }
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio did not issue a staff token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogInformation("Studio staff token issued; expires {Expires:O}", _expires);
            return _token;
        }
        catch (ApiException ex)
        {
            _logger.LogError("Studio staff token request refused with HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio rejected the integration's staff login.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token if it is still the one that was rejected.</summary>
    public void Invalidate(string rejected)
    {
        if (string.Equals(_token, rejected, StringComparison.Ordinal))
            _token = null;
    }
}
