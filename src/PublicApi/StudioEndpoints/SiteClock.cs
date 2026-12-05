using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's local clock. Mindbody reports class and availability times as the site's local
/// wall-clock time, and it reads the dates we send as instants that it converts to site time, so
/// every date and time that crosses the boundary goes through the site's own time zone, which is
/// read from the site and refreshed regularly (a process that runs for weeks follows daylight saving).
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;

    public SiteClock(MindbodyGateway gateway)
    {
        _gateway = gateway;
    }

    /// <summary>Loads (or refreshes) the site time zone. Call before using the members below.</summary>
    public async Task EnsureAsync(CancellationToken ct)
    {
        if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < Lifetime) return;
        await _lock.WaitAsync(ct);
        try
        {
            if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < Lifetime) return;
            try
            {
                var id = int.TryParse(_gateway.SiteId, out var siteId) ? siteId : (int?)null;
                // This read is public: the studio refuses it when a staff token comes with it.
                var response = await _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    RequestSiteIds = id == null ? null : new[] { id.Value },
                }, new RequestOptions { Headers = new[] { new HeaderParam("authorization", null) } }, ct);
                var name = response.Sites?.FirstOrDefault(s => id == null || s.Id == id)?.TimeZone;
                _zone = Resolve(name);
                _loadedAt = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && _zone != null)
            {
                _loadedAt = DateTimeOffset.UtcNow - Lifetime + TimeSpan.FromMinutes(5);   // keep the last zone, retry soon
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw _gateway.Translate(ex);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static TimeZoneInfo Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException(503, "The studio's time zone could not be determined.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(name); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException) { }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windows) && windows != null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(windows); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException) { }
        }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana) && iana != null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException) { }
        }
        throw new StudioException(503, $"The studio's time zone '{name}' is not known to this server.");
    }

    public TimeZoneInfo Zone => _zone ?? throw new StudioException(503, "The studio's time zone could not be determined.");

    /// <summary>The studio's current date-time, with its UTC offset.</summary>
    public DateTimeOffset Now => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone);

    /// <summary>A wall-clock time the studio reported, as a date-time with the studio's offset.</summary>
    public DateTimeOffset Local(DateTimeOffset reported) => FromWall(reported.DateTime);

    public DateTimeOffset FromWall(DateTime wall)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = Zone.IsInvalidTime(unspecified)
            ? Zone.GetUtcOffset(unspecified.AddHours(1))
            : Zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>Midnight starting the given studio date, as the instant to send for "that day".</summary>
    public DateTimeOffset Day(DateOnly day) => FromWall(day.ToDateTime(TimeOnly.MinValue));
}
