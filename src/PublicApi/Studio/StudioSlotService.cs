using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.AppointmentApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotList(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool IsComplete);

public class StudioSlotService
{
    public const int MaxDays = 366;
    private const int MaxPages = 50;

    private readonly MindbodyGateway _gw;
    private readonly StudioReferenceData _ref;
    private readonly TimeProvider _time;

    public StudioSlotService(MindbodyGateway gw, StudioReferenceData reference, TimeProvider? time = null)
    {
        _gw = gw;
        _ref = reference;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The times of day a session of this type may start (the studio's grid).</summary>
    public async Task<(List<TimeSpan> Times, bool Complete)> StartGrid(int sessionTypeId, CancellationToken ct)
    {
        var complete = true;
        var raw = new List<string>();
        var (paged, ok) = await MindbodyGateway.ReadPages<string>(async (offset, limit) =>
        {
            var r = await _gw.Read((token, o) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, ct), ct);
            // the per-type list always comes whole on the first page; use it when present
            var perType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
            if (perType is not null && offset == 0)
                raw = perType.ToList();
            return (r.ActiveSessionTimes, r.PaginationResponse?.TotalResults);
        }, MaxPages, ct);
        if (raw.Count == 0) { raw = paged; complete = ok; }

        var times = new SortedSet<TimeSpan>();
        foreach (var text in raw)
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                times.Add(t);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                times.Add(dt.DateTime.TimeOfDay);   // a clock reading; the studio's times are site-local
        }
        return (times.ToList(), complete);
    }

    public async Task<StudioSlotList> List(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null)
            throw StudioException.BadRequest("MissingSessionType", "'sessionTypeId' is required.");
        var zone = await _ref.GetSiteZone(ct);
        if (!StudioTime.TryParseDate(from, zone, out var start))
            throw StudioException.BadRequest("InvalidFrom", "'from' is required: a date (yyyy-MM-dd) or an ISO-8601 date-time with an offset.");
        if (!StudioTime.TryParseDate(to, zone, out var end))
            throw StudioException.BadRequest("InvalidTo", "'to' is required: a date (yyyy-MM-dd) or an ISO-8601 date-time with an offset.");
        if (end < start) throw StudioException.BadRequest("InvalidRange", "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxDays)
            throw StudioException.BadRequest("RangeTooLong", $"The range may cover at most {MaxDays} days.");

        var type = await _ref.FindSessionType(sessionTypeId.Value, ct)
            ?? throw StudioException.NotFound("SessionTypeNotFound", "No bookable session type has that id.");
        if (type.DefaultTimeLength is null or <= 0)
            throw new StudioException(503, "SessionLengthUnknown", "The studio does not state how long this session type lasts.");

        var (grid, complete) = await StartGrid(sessionTypeId.Value, ct);
        return new StudioSlotList(sessionTypeId.Value, Expand(grid, start, end, type.DefaultTimeLength.Value, zone, _time.GetUtcNow()), complete);
    }

    /// <summary>Every day in the range gets the whole grid; times that already started are left out.</summary>
    public static List<StudioSlotDto> Expand(IReadOnlyList<TimeSpan> grid, DateOnly start, DateOnly end, int lengthMinutes,
        TimeZoneInfo zone, DateTimeOffset now)
    {
        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var tod in grid)
            {
                var local = day.ToDateTime(TimeOnly.FromTimeSpan(tod));
                if (zone.IsInvalidTime(local)) continue;   // does not exist on that day (DST gap)
                var s = StudioTime.FromSiteLocal(local, zone);
                if (s <= now) continue;
                slots.Add(new StudioSlotDto(s, s.AddMinutes(lengthMinutes)));
            }
        }
        return slots;
    }
}
