using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed record StudioClassDto(
    int Id, int? ClassScheduleId, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, long? StaffId, string? StaffName, int? SpotsLeft);

public sealed record StudioClassList(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Items, bool Truncated, DateOnly? NextFrom);

public sealed record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public sealed record StudioSlotList(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Items, bool Truncated, DateOnly? NextFrom);

/// <summary>Classes and session times, read from Mindbody and presented in the site's local time with offsets.</summary>
public sealed class StudioScheduleService
{
    public const int DefaultDays = 7;
    public const int MaxClassDays = 92;
    private const int MaxClassPages = 20;
    private const int MaxSlots = 5000;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioReference _reference;
    private readonly ILogger<StudioScheduleService> _logger;

    public StudioScheduleService(MindbodyGateway gateway, SiteClock clock, StudioReference reference, ILogger<StudioScheduleService> logger)
    {
        _gateway = gateway;
        _clock = clock;
        _reference = reference;
        _logger = logger;
    }

    /// <summary>Why a shopper cannot attend the class, or null when they can.</summary>
    public static string? WhyNotAttendable(Class k, DateTimeOffset now)
    {
        if (k.StartDateTime is null || k.EndDateTime is null) return "The class has no scheduled time.";
        if (k.IsCanceled == true) return "The class is cancelled.";
        if (k.Active == false) return "The class is not open to shoppers.";
        if (k.IsAvailable == false) return "The class cannot be booked.";
        if (k.StartDateTime.Value <= now) return "The class has already started.";
        if (k.BookingWindow?.StartDateTime is { } open && open > now) return "Booking for the class is not open yet.";
        if (k.BookingWindow?.EndDateTime is { } close && close < now) return "Booking for the class has closed.";
        if (k.MaxCapacity is { } max && k.TotalBooked is { } booked && booked >= max) return "The class is full.";
        if (k.WebCapacity is > 0 && k.WebBooked is { } web && web >= k.WebCapacity) return "The class is full.";
        return null;
    }

    private static int? SpotsLeft(Class k)
    {
        if (k.MaxCapacity is not { } max || k.TotalBooked is not { } booked) return null;
        var left = max - booked;
        if (k.WebCapacity is > 0 && k.WebBooked is { } web) left = Math.Min(left, k.WebCapacity.Value - web);
        return Math.Max(left, 0);
    }

    public async Task<StudioClassList> ListClassesAsync(DateOnly? from, DateOnly? to, string? mindbodyClientId, CancellationToken ct)
    {
        var site = await _clock.GetAsync(ct);
        var start = from ?? site.Today;
        var end = to ?? (from is null ? site.Today.AddDays(DefaultDays) : start.AddDays(DefaultDays));
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxClassDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxClassDays} days; ask for a shorter range.");

        var rangeStart = site.StartOfDay(start);
        var rangeEnd = site.StartOfDay(end.AddDays(1));
        var now = site.Now;

        // Mindbody compares dates only, so ask for a day more on each side and cut to the exact instants here.
        var (classes, complete) = await MindbodyGateway.PageAllAsync<Class>((offset, limit) =>
            _gateway.CallAsync("GetClasses", async token =>
            {
                var r = await _gateway.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestStartDateTime = site.StartOfDay(start.AddDays(-1)),
                    RequestEndDateTime = site.StartOfDay(end.AddDays(1)),
                    RequestHideCanceledClasses = true,
                    RequestClientId = mindbodyClientId,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse?.TotalResults);
            }, ct), MaxClassPages);

        classes = classes.Select(k => Normalize(k, site)).ToList();
        var items = classes
            .Where(k => k.Id is not null && k.StartDateTime is { } s && s >= rangeStart && s < rangeEnd)
            .Where(k => WhyNotAttendable(k, now) is null)
            .OrderBy(k => k.StartDateTime)
            .Select(k => ToDto(k, site))
            .ToList();

        DateOnly? nextFrom = null;
        if (!complete && classes.Count > 0)
            nextFrom = classes.Where(k => k.StartDateTime is not null).Select(k => site.DateOf(k.StartDateTime!.Value)).DefaultIfEmpty(start).Max();
        return new StudioClassList(start, end, items, !complete, nextFrom);
    }

    private static StudioClassDto ToDto(Class k, SiteTime site) => new(
        k.Id!.Value, k.ClassScheduleId, k.ClassDescription?.Name,
        site.ToSite(k.StartDateTime!.Value), site.ToSite(k.EndDateTime!.Value),
        k.Location?.Id, k.Location?.Name, k.Staff?.Id, k.Staff?.Name ?? k.Staff?.DisplayName, SpotsLeft(k));

    /// <summary>One class of the timetable by id, or null. Looks a year ahead, as the timetable is dated.</summary>
    public async Task<Class?> FindClassAsync(int classId, string? mindbodyClientId, CancellationToken ct)
    {
        var site = await _clock.GetAsync(ct);
        var today = site.Today;
        var r = await _gateway.CallAsync("GetClasses(by id)", token => _gateway.Client.ClassApi.GetClasses(
            new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClassIds = [classId],
                RequestStartDateTime = site.StartOfDay(today.AddDays(-1)),
                RequestEndDateTime = site.StartOfDay(today.AddDays(400)),
                RequestClientId = mindbodyClientId,
            }, cancellationToken: ct), ct);
        var found = r.Classes?.FirstOrDefault(k => k.Id == classId);
        return found is null ? null : Normalize(found, site);
    }

    /// <summary>Class times arrive as site wall-clock times without an offset; give them the site's offset.</summary>
    private static Class Normalize(Class k, SiteTime site) => k with
    {
        StartDateTime = site.FromWall(k.StartDateTime),
        EndDateTime = site.FromWall(k.EndDateTime),
        BookingWindow = k.BookingWindow is null ? null : k.BookingWindow with
        {
            StartDateTime = site.FromWall(k.BookingWindow.StartDateTime),
            EndDateTime = site.FromWall(k.BookingWindow.EndDateTime),
        },
    };

    public async Task<StudioSlotList> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        var type = await _reference.GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is null or <= 0)
            throw StudioException.Unprocessable($"Session type {sessionTypeId} has no session length, so its times cannot be listed.");

        var site = await _clock.GetAsync(ct);
        var response = await _gateway.CallAsync("GetActiveSessionTimes", token => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct), ct);

        // The per-type list is complete; the top-level list is paged.
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var text in raw)
        {
            if (TryParseTimeOfDay(text, out var t)) times.Add(t);
            else _logger.LogWarning("Unreadable session time '{Time}' for session type {SessionType}", text, sessionTypeId);
        }
        if (raw.Count > 0 && times.Count == 0)
            throw new StudioException(502, "The studio returned session times that could not be understood.");

        var now = site.Now;
        var length = TimeSpan.FromMinutes(minutes.Value);
        var items = new List<StudioSlotDto>();
        DateOnly? nextFrom = null;
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var perDay = new List<StudioSlotDto>(times.Count);
            foreach (var time in times)
            {
                if (site.Attach(day.ToDateTime(time)) is not { } start) continue; // wall time skipped by a clock change
                if (start <= now) continue; // cannot start a session in the past
                perDay.Add(new StudioSlotDto(start, start + length));
            }
            if (items.Count + perDay.Count > MaxSlots)
            {
                nextFrom = day; // this day is not in the answer; ask again from here
                break;
            }
            items.AddRange(perDay);
        }
        return new StudioSlotList(sessionTypeId, from, to, items, nextFrom is not null, nextFrom);
    }

    private static bool TryParseTimeOfDay(string? text, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return true;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            time = TimeOnly.FromDateTime(dto.DateTime); // wall clock as the studio wrote it
            return true;
        }
        return false;
    }
}
