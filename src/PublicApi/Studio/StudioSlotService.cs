using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool Truncated);

/// <summary>Feature 2: the times a session of one type can start on each day, whether or not a trainer is free.</summary>
public class StudioSlotService
{
    private readonly MindbodyGateway _gateway;
    private readonly StudioClock _clock;

    public StudioSlotService(MindbodyGateway gateway, StudioClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    /// <summary>The appointment session type with this id, as the studio offers it; null when it is not one.</summary>
    public async Task<SessionType?> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.SessionTypes,
            r => r.PaginationResponse,
            ct);

        var found = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == Type1.Appointment);
        if (found == null && cut)
            throw new StudioException(424, "studio_unavailable", "The session types could not be looked up right now.");
        return found;
    }

    public async Task<StudioSlotListDto> ListAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null)
            throw StudioException.BadRequest("missing_session_type", "'sessionTypeId' is required.");
        if (from is null || to is null)
            throw StudioException.BadRequest("missing_range", "'from' and 'to' dates are required.");
        if (to < from)
            throw StudioException.BadRequest("invalid_range", "'from' must not be after 'to'.");
        if (to.Value.DayNumber - from.Value.DayNumber > StudioClassService.MaxRangeDays)
            throw StudioException.BadRequest("range_too_large",
                $"The range may not be longer than {StudioClassService.MaxRangeDays} days.");

        var type = await FindSessionTypeAsync(sessionTypeId.Value, ct)
            ?? throw StudioException.NotFound("session_type_not_found",
                $"Session type {sessionTypeId} is not an appointment session type the studio offers.");

        var length = type.DefaultTimeLength;
        if (length is null or <= 0)
            throw new StudioException(424, "session_length_unknown", "The studio does not say how long this session type lasts.");

        var response = await _gateway.CallAsync((token, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
            }, cancellationToken: c), ct);

        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
            ?? Array.Empty<string>();
        var times = new SortedSet<TimeSpan>();
        foreach (var text in raw)
        {
            if (!TryParseTimeOfDay(text, out var t))
                throw new StudioException(424, "studio_unreadable", "The studio listed a session time this app could not read.");
            times.Add(t);
        }

        var zone = await _clock.GetZoneAsync(ct);
        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(t));
                if (zone.IsInvalidTime(wall)) continue; // a time that does not exist on a clock-change day
                var start = StudioClock.FromWallClock(wall, zone);
                slots.Add(new StudioSlotDto(start, start.AddMinutes(length.Value)));
            }
        }
        return new StudioSlotListDto(sessionTypeId.Value, slots, false);
    }

    /// <summary>Mindbody lists start times either as a time of day or as a full date-time; only the time of day matters.</summary>
    public static bool TryParseTimeOfDay(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out time) && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
            return true;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            time = dt.TimeOfDay;
            return true;
        }
        return false;
    }
}
