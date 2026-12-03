using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using MbClass = MindbodyPublicApi.Models.Class;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Staff, int? Capacity, int? FreePlaces);

public record StudioClassList(IReadOnlyList<StudioClassDto> Classes, bool IsComplete);

public class StudioClassService
{
    public const int MaxDays = 366;
    private const int ChunkDays = 31;
    private const int MaxPagesPerChunk = 20;

    private readonly MindbodyGateway _gw;
    private readonly StudioReferenceData _ref;
    private readonly CatalogContext _db;
    private readonly TimeProvider _time;

    public StudioClassService(MindbodyGateway gw, StudioReferenceData reference, CatalogContext db, TimeProvider? time = null)
    {
        _gw = gw;
        _ref = reference;
        _db = db;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The classes a shopper can attend: active, not cancelled, still ahead, with a place free.</summary>
    public static bool IsOfferedToShoppers(MbClass c, DateTimeOffset startInstant, DateTimeOffset now) =>
        c.Active == true && IsBookable(c, startInstant, now) && c.IsAvailable != false;

    /// <summary>The staff variant: any class of the timetable that is not cancelled, full or past.</summary>
    public static bool IsBookable(MbClass c, DateTimeOffset startInstant, DateTimeOffset now)
    {
        if (c.IsCanceled == true || startInstant <= now) return false;
        if (c.MaxCapacity.HasValue && (c.TotalBooked ?? 0) >= c.MaxCapacity.Value) return false;
        if (c.WebCapacity is > 0 && (c.WebBooked ?? 0) >= c.WebCapacity.Value) return false;
        return true;
    }

    public async Task<StudioClassList> List(string? from, string? to, string? owner, CancellationToken ct)
    {
        var zone = await _ref.GetSiteZone(ct);
        var now = _time.GetUtcNow();
        var today = StudioTime.Today(zone, now);

        var start = today;
        var end = today.AddDays(7);
        if (from is not null && !StudioTime.TryParseDate(from, zone, out start))
            throw StudioException.BadRequest("InvalidFrom", "'from' must be a date (yyyy-MM-dd) or an ISO-8601 date-time with an offset.");
        if (to is not null && !StudioTime.TryParseDate(to, zone, out end))
            throw StudioException.BadRequest("InvalidTo", "'to' must be a date (yyyy-MM-dd) or an ISO-8601 date-time with an offset.");
        if (from is not null && to is null) end = start.AddDays(7);
        if (end < start) throw StudioException.BadRequest("InvalidRange", "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxDays)
            throw StudioException.BadRequest("RangeTooLong", $"The range may cover at most {MaxDays} days.");

        var clientId = owner is null ? null
            : (await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Owner == owner && l.State == StudioClientLink.Linked, ct))?.MindbodyClientId;

        var (classes, complete) = await Fetch(start, end, zone, null, clientId, ct);
        var offered = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (c.StartDateTime is null || c.EndDateTime is null || c.Id is null) continue;
            var s = StudioTime.FromSiteLocal(c.StartDateTime.Value, zone);
            var e = StudioTime.FromSiteLocal(c.EndDateTime.Value, zone);
            if (!IsOfferedToShoppers(c, s, now)) continue;
            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end) continue;
            offered.Add(new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, s, e, c.Location?.Id, c.Location?.Name,
                c.Staff?.DisplayName ?? c.Staff?.Name, c.MaxCapacity,
                c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null));
        }
        return new StudioClassList(offered.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList(), complete);
    }

    /// <summary>Reads the timetable in 31-day windows, each fully paged. Stops early when a class id is found.</summary>
    public async Task<(List<MbClass> Classes, bool Complete)> Fetch(DateOnly start, DateOnly end, TimeZoneInfo zone,
        int? classId, string? clientId, CancellationToken ct)
    {
        var all = new List<MbClass>();
        var seen = new HashSet<int>();
        var complete = true;
        for (var chunkStart = start; chunkStart <= end; chunkStart = chunkStart.AddDays(ChunkDays))
        {
            var chunkEnd = chunkStart.AddDays(ChunkDays - 1) < end ? chunkStart.AddDays(ChunkDays - 1) : end;
            var from = StudioTime.StartOfDay(chunkStart, zone);
            var until = StudioTime.EndOfDay(chunkEnd, zone);
            var (items, ok) = await MindbodyGateway.ReadPages<MbClass>(async (offset, limit) =>
            {
                var r = await _gw.Read((token, o) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestStartDateTime = from,
                    RequestEndDateTime = until,
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestClassIds = classId.HasValue ? new[] { classId.Value } : null,
                    RequestClientId = clientId,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, o, ct), ct);
                return (r.Classes, r.PaginationResponse?.TotalResults);
            }, MaxPagesPerChunk, ct);
            complete &= ok;
            foreach (var c in items)
                if (c.Id is null || seen.Add(c.Id.Value)) all.Add(c);
            if (classId.HasValue && all.Count > 0) break;
        }
        return (all, complete);
    }

    /// <summary>
    /// Finds a class in the timetable window (site today .. +366 days). A search that cannot finish
    /// fails closed: a class is never assumed to be offered.
    /// </summary>
    public async Task<(MbClass Class, DateTimeOffset Start, DateTimeOffset End)?> FindUpcoming(int classId, CancellationToken ct)
    {
        var zone = await _ref.GetSiteZone(ct);
        var today = StudioTime.Today(zone, _time.GetUtcNow());
        var (classes, complete) = await Fetch(today, today.AddDays(MaxDays - 1), zone, classId, null, ct);
        var c = classes.FirstOrDefault(x => x.Id == classId);
        if (c is null)
        {
            if (!complete)
                throw new StudioException(504, "StudioUnavailable", "The class could not be looked up in time.");
            return null;
        }
        if (c.StartDateTime is null || c.EndDateTime is null) return null;
        return (c, StudioTime.FromSiteLocal(c.StartDateTime.Value, zone), StudioTime.FromSiteLocal(c.EndDateTime.Value, zone));
    }
}
