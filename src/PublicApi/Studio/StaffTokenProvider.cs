using System;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the studio staff user token for the life of the process: issues it, renews it before it
/// expires (up to the renewal limit), and re-issues it when renewal fails. Credentials are read from
/// configuration at every issue so a rotated password takes effect without a restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private const int MaxRenewals = 7;
    private static readonly TimeSpan RenewWhenLeft = TimeSpan.FromHours(2);

    private readonly MindbodyPublicApiClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;
    private int _renewals;

    public StaffTokenProvider(MindbodyPublicApiClient client, IConfiguration configuration, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _time = TimeProvider.System;
    }

    private string SiteId => _configuration["Mindbody:SiteId"] ?? throw new StudioException(502, "The studio is not configured.");

    /// <param name="rejected">The token a call was just refused with; it is replaced even if it still looks valid.</param>
    public async Task<string> GetTokenAsync(CancellationToken ct, string? rejected = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_token is not null && rejected is not null && rejected == _token)
                _token = null; // refused by the studio: start over with a fresh issue
            if (_token is not null && _expires - now > RenewWhenLeft)
                return _token;

            if (_token is not null && _renewals < MaxRenewals && _expires > now)
            {
                try
                {
                    var renewed = await RenewAsync(_token, ct);
                    _token = renewed.token;
                    _expires = renewed.expires;
                    _renewals++;
                    return _token;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Studio token renewal failed ({Type}); issuing a new token.", ex.GetType().Name);
                }
            }

            var issued = await IssueAsync(ct);
            _token = issued.token;
            _expires = issued.expires;
            _renewals = 0;
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(string token, DateTimeOffset expires)> IssueAsync(CancellationToken ct)
    {
        var user = _configuration["Mindbody:Username"];
        var password = _configuration["Mindbody:Password"];
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
            throw new StudioException(502, "The studio is not configured.");
        try
        {
            var r = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = SiteId,
                Body = new IssueRequest { Username = user, Password = password },
            }, new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);
            if (string.IsNullOrEmpty(r.AccessToken))
                throw new StudioException(502, "The studio did not issue an access token.");
            return (r.AccessToken, r.Expires ?? _time.GetUtcNow().AddHours(23));
        }
        catch (MindbodyPublicApi.Core.Exceptions.SdkException ex)
        {
            _logger.LogError("Studio token could not be issued: {Type}", ex.GetType().Name);
            throw new StudioException(502, "The studio is unavailable.", ex);
        }
    }

    private async Task<(string token, DateTimeOffset expires)> RenewAsync(string current, CancellationToken ct)
    {
        var r = await _client.UserToken.RenewToken(new RenewTokenRequest { SiteId = SiteId, Authorization = current },
            new MindbodyPublicApi.Core.RequestOptions { MaxRetries = 0 }, ct);
        if (!r.TryGetValue("AccessToken", out var t) || t.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(t.GetString()))
            throw new InvalidOperationException("renew returned no token");
        var token = t.GetString()!;
        DateTimeOffset expires;
        if (r.TryGetValue("Expires", out var e) && e.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(e.GetString(), out var parsed))
            expires = parsed;
        else
            expires = new JwtSecurityTokenHandler().ReadJwtToken(token).ValidTo; // the token's own exp claim (UTC)
        return (token, new DateTimeOffset(DateTime.SpecifyKind(expires.UtcDateTime, DateTimeKind.Utc)));
    }
}
