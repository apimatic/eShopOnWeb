using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio site looks like: its time zone, locations, session types and client rules.</summary>
public sealed record StudioSiteFacts(
    TimeZoneInfo TimeZone,
    IReadOnlyList<Location> Locations,
    IReadOnlyDictionary<int, SessionType> SessionTypes,
    IReadOnlyList<string> ReferralTypes,
    IReadOnlyList<string> RequiredClientFields,
    DateTimeOffset LoadedAt);

/// <summary>
/// Site facts, refreshed when they are older than ten minutes, so a long-running app notices a changed
/// location list, session type or required field without a restart.
/// </summary>
public class StudioSiteCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StudioSiteFacts? _facts;

    public StudioSiteCache(MindbodyGateway gateway) => _gateway = gateway;

    public async Task<StudioSiteFacts> GetAsync(CancellationToken ct)
    {
        var facts = _facts;
        if (facts is not null && DateTimeOffset.UtcNow - facts.LoadedAt < Lifetime) return facts;

        await _gate.WaitAsync(ct);
        try
        {
            facts = _facts;
            if (facts is not null && DateTimeOffset.UtcNow - facts.LoadedAt < Lifetime) return facts;
            try
            {
                _facts = facts = await LoadAsync(ct);
            }
            catch (StudioException) when (facts is not null)
            {
                // Mindbody is having a moment: keep serving the last facts rather than failing every request.
            }
            return facts ?? throw new StudioException(503, "The studio system is not available right now.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StudioSiteFacts> LoadAsync(CancellationToken ct)
    {
        var site = await _gateway.GetSiteAsync(ct);
        TimeZoneInfo tz;
        try
        {
            tz = TimeZoneInfo.FindSystemTimeZoneById(site.TimeZone ?? string.Empty);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(503, "The studio time zone is not known to this server.", inner: ex);
        }

        var locations = await _gateway.GetLocationsAsync(ct);
        var sessionTypes = await _gateway.GetSessionTypesAsync(ct);
        var referrals = await _gateway.GetReferralTypesAsync(ct);
        var required = await _gateway.GetRequiredClientFieldsAsync(ct);

        return new StudioSiteFacts(
            tz,
            locations,
            sessionTypes.Where(s => s.Id is not null).GroupBy(s => s.Id!.Value).ToDictionary(g => g.Key, g => g.First()),
            referrals,
            required,
            DateTimeOffset.UtcNow);
    }

    public static bool IsAppointment(SessionType type) => type.Type is { } t && t == Type1.Appointment;
}

/// <summary>Site-local wall clock to an instant with its UTC offset, and back.</summary>
public static class SiteTime
{
    public static DateTime Today(TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.Utc, tz).Date;

    public static DateTime NowWall(TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.Utc, tz);

    /// <summary>
    /// The instant a site-local clock time happens, with the site's offset on that date. A time skipped by a
    /// clock change gives null; a time that happens twice gives the first.
    /// </summary>
    public static DateTimeOffset? ToOffset(DateTime wall, TimeZoneInfo tz)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(wall)) return null;
        var offset = tz.IsAmbiguousTime(wall)
            ? tz.GetAmbiguousTimeOffsets(wall).Max()
            : tz.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>The instant for a class or booking time; a skipped clock time is nudged an hour forward.</summary>
    public static DateTimeOffset ToOffsetLenient(DateTime wall, TimeZoneInfo tz) =>
        ToOffset(wall, tz) ?? ToOffset(wall.AddHours(1), tz)!.Value.AddHours(-1);

    public static DateTime ToWall(DateTimeOffset instant, TimeZoneInfo tz) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, tz).DateTime, DateTimeKind.Unspecified);
}
