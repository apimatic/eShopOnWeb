using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to Mindbody: holds the SDK client, the staff user token (re-issued before
/// it expires and when refused as unauthenticated, so the process never needs a restart) and the
/// total time budget of every inbound request.
/// </summary>
public class MindbodyGateway
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SiteInfoTtl = TimeSpan.FromHours(1);

    private readonly IConfiguration _config;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private TimeZoneInfo? _siteZone;
    private DateTimeOffset _siteZoneFetched;

    public MindbodyGateway(MindbodyPublicApiClient client, IConfiguration config, ILogger<MindbodyGateway> logger, TimeProvider? time = null)
    {
        Client = client;
        _config = config;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public MindbodyPublicApiClient Client { get; }

    /// <summary>The configured site id.</summary>
    public string SiteId => _config[$"{MindbodyOptions.SectionName}:SiteId"]!;

    /// <summary>Runs a unit of work under the total budget, linked to the caller's cancellation.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken callerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new StudioException(503, "The studio did not answer in time. Please try again.", 5);
        }
    }

    /// <summary>Calls the studio with the staff token; a 401 re-issues the token and the call is sent once more.</summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(false, ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("Studio refused the staff token (401); issuing a new one.");
            token = await GetTokenAsync(true, ct, token);
            return await call(token);
        }
    }

    private async Task<string> GetTokenAsync(bool force, CancellationToken ct, string? rejected = null)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            var usable = _token is not null && now < _tokenExpires - TokenMargin;
            // when forced, another request may already have replaced the rejected token
            if (usable && (!force || _token != rejected))
                return _token!;

            var issued = await Client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = SiteId,
                Body = new IssueRequest
                {
                    Username = _config[$"{MindbodyOptions.SectionName}:Username"],
                    Password = _config[$"{MindbodyOptions.SectionName}:Password"],
                },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new StudioException(502, "The studio did not issue a staff token.");

            _token = issued.AccessToken;
            // tokens live about a day; assume a short life when the expiry is missing
            _tokenExpires = issued.Expires?.ToUniversalTime() ?? now.AddHours(1);
            _logger.LogInformation("Studio staff token issued; expires {Expires}", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>The studio's time zone (the studio sends wall-clock times without an offset).</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_siteZone is not null && now - _siteZoneFetched < SiteInfoTtl)
            return _siteZone;

        await _siteLock.WaitAsync(ct);
        try
        {
            if (_siteZone is not null && now - _siteZoneFetched < SiteInfoTtl)
                return _siteZone;

            // GetSites has no SiteId member on its request; the studio wants it as a header.
            var response = await CallAsync(token => Client.SiteApi.GetSites(
                new GetSitesOperationRequest { Authorization = token },
                new RequestOptions { Headers = [new HeaderParam("siteId", SiteId)] },
                ct), ct);

            var tz = response.Sites is { Count: > 0 } sites ? sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(tz))
                throw new StudioException(502, "The studio did not report its time zone.");
            try
            {
                _siteZone = TimeZoneInfo.FindSystemTimeZoneById(tz);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, $"The studio's time zone '{tz}' is not known to this server.", null, ex);
            }
            _siteZoneFetched = now;
            return _siteZone;
        }
        finally
        {
            _siteLock.Release();
        }
    }

    /// <summary>
    /// Studio date-times arrive as wall-clock times with no offset (the SDK stamps them with the server's own
    /// offset). Read the wall clock and give it the studio's offset for that moment.
    /// </summary>
    public static DateTimeOffset Localize(DateTimeOffset raw, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(raw.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, ZoneOffset(zone, wall));
    }

    /// <summary>
    /// What the studio expects on the way in: the studio's wall-clock time carried with a zero offset. An offset
    /// such as -08:00 is converted to UTC by the studio and then read as studio time, shifting every time.
    /// </summary>
    public static DateTimeOffset Wire(DateTimeOffset studioLocal) => new(studioLocal.DateTime, TimeSpan.Zero);

    public static DateTimeOffset At(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var wall = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, ZoneOffset(zone, wall));
    }

    private static TimeSpan ZoneOffset(TimeZoneInfo zone, DateTime wall)
    {
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return zone.GetUtcOffset(wall);
    }
}
