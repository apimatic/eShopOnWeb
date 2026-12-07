using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Reference data of the studio (time zone, locations, referral types, required client fields,
/// appointment session types). Cached for a short time so the long-running process picks up
/// changes made at the studio, and refreshed single-flight.
/// </summary>
public class StudioDirectory
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Snapshot? _snapshot;

    public StudioDirectory(MindbodyGateway gateway, TimeProvider? clock = null)
    {
        _gateway = gateway;
        _clock = clock ?? TimeProvider.System;
    }

    public sealed record Snapshot(
        DateTimeOffset LoadedAt,
        TimeZoneInfo TimeZone,
        IReadOnlyList<Location> Locations,
        IReadOnlyList<string> ReferralTypes,
        IReadOnlyList<string> RequiredClientFields,
        IReadOnlyList<SessionType> SessionTypes);

    public async Task<Snapshot> GetAsync(CancellationToken ct)
    {
        var snap = _snapshot;
        if (snap != null && _clock.GetUtcNow() - snap.LoadedAt < Ttl)
        {
            return snap;
        }

        await _gate.WaitAsync(ct);
        try
        {
            snap = _snapshot;
            if (snap != null && _clock.GetUtcNow() - snap.LoadedAt < Ttl)
            {
                return snap;
            }

            string siteId = _gateway.Settings.SiteId;
            // GetSites has no siteId member on its request record, but the token is bound to the site: send the header.
            var sites = await _gateway.CallAsync(t => _gateway.Client.SiteApi.GetSites(
                new GetSitesOperationRequest { RequestSiteIds = int.TryParse(siteId, out var id) ? [id] : null, Authorization = t },
                new RequestOptions { Headers = [new HeaderParam("siteId", siteId)] }, ct), ct);
            var site = sites.Sites?.FirstOrDefault();
            var tz = ResolveTimeZone(site?.TimeZone);

            var locationsTask = _gateway.CallAsync(t => _gateway.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = siteId, Authorization = t, RequestLimit = 200 }, cancellationToken: ct), ct);
            var referralsTask = _gateway.CallAsync(t => _gateway.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = siteId, Authorization = t }, cancellationToken: ct), ct);
            var requiredTask = _gateway.CallAsync(t => _gateway.Client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { SiteId = siteId, Authorization = t }, cancellationToken: ct), ct);
            var typesTask = _gateway.CallAsync(t => _gateway.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest { SiteId = siteId, Authorization = t, RequestLimit = 200 }, cancellationToken: ct), ct);
            await Task.WhenAll(locationsTask, referralsTask, requiredTask, typesTask);
            var locations = locationsTask.Result;
            var referrals = referralsTask.Result;
            var required = requiredTask.Result;
            var types = typesTask.Result;

            _snapshot = snap = new Snapshot(
                _clock.GetUtcNow(),
                tz,
                locations.Locations ?? [],
                referrals.ReferralTypes ?? [],
                required.RequiredClientFields ?? [],
                types.SessionTypes ?? []);
            return snap;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new StudioException(503, "The studio's time zone is not available.");
        }
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && windows != null)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(windows);
            }
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana != null)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(iana);
            }
            throw new StudioException(503, "The studio's time zone is not available.", ex);
        }
    }
}

/// <summary>
/// Mindbody sends class times as the studio's wall-clock time with no offset (the SDK reads such text as UTC)
/// and some availability times with the studio's offset. Either way the wall clock is the <c>DateTime</c> part
/// of the value and the studio time zone gives the real offset. What is sent to Mindbody is a real instant.
/// </summary>
public static class StudioTime
{
    public static DateTimeOffset FromWall(DateTimeOffset sdkValue, TimeZoneInfo tz) => FromWall(sdkValue.DateTime, tz);

    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }
        return new DateTimeOffset(unspecified, tz.GetUtcOffset(unspecified));
    }

    /// <summary>
    /// A calendar day as Mindbody wants it: a real instant (it honours the "Z"), taken at noon of the studio's
    /// day so the studio-local date is the intended one whatever the offset.
    /// </summary>
    public static DateTimeOffset DayToWire(DateTime day, TimeZoneInfo tz) =>
        FromWall(day.Date.AddHours(12), tz).ToUniversalTime();

    /// <summary>
    /// AddAppointment reads the digits of the start as the studio's wall clock and ignores the "Z",
    /// so the wall clock is sent, labelled the way the SDK serialises it.
    /// </summary>
    public static DateTimeOffset WallToWire(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    public static DateTime WallOf(DateTimeOffset instant, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTime(instant, tz).DateTime;

    public static DateOnly TodayAt(TimeZoneInfo tz, TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), tz).DateTime);

    /// <summary>ISO-8601 date-time with its UTC offset, e.g. 2026-12-07T09:15:00-08:00.</summary>
    public static string Iso(DateTimeOffset value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
}
