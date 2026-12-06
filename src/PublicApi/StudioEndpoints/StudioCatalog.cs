using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Read-only studio features: the class timetable, session start times and the trainers.</summary>
public sealed class StudioCatalog
{
    public const int MaxClassDays = 62;
    public const int MaxSlotDays = 366;
    private const int WindowDays = 7;

    private readonly StudioGateway _gateway;

    public StudioCatalog(StudioGateway gateway) => _gateway = gateway;

    public static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
    }

    // ------------------------------------------------------------------ classes

    public Task<ListStudioClassesResponse> ListClasses(Guid correlationId, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        _gateway.Bounded(async token =>
        {
            var site = await _gateway.GetSiteTimeZone(token);
            // No range: today and the following 7 days (studio calendar).
            var start = from ?? await _gateway.SiteToday(token);
            var end = to ?? start.AddDays(7);
            if (end < start)
                throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber + 1 > MaxClassDays)
                throw StudioException.BadRequest($"The range may cover at most {MaxClassDays} days.");

            var response = new ListStudioClassesResponse(correlationId);
            var seen = new HashSet<int>();
            for (var windowStart = start; windowStart <= end; windowStart = windowStart.AddDays(WindowDays))
            {
                var windowEnd = windowStart.AddDays(WindowDays - 1) < end ? windowStart.AddDays(WindowDays - 1) : end;
                var ws = windowStart;
                var (classes, truncated) = await _gateway.Walk(
                    (limit, offset) => _gateway.Read(t => _gateway.Client.ClassApi.GetClasses(new()
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = t,
                        RequestStartDateTime = StudioGateway.DayParam(ws, site),
                        RequestEndDateTime = StudioGateway.DayParam(windowEnd, site),
                        RequestHideCanceledClasses = true,
                        RequestSchedulingWindow = true,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, cancellationToken: token), token),
                    r => r.Classes, r => r.PaginationResponse?.TotalResults);
                response.IsTruncated |= truncated;

                foreach (var c in classes)
                {
                    if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
                    if (!IsAttendable(c)) continue;
                    var day = DateOnly.FromDateTime(c.StartDateTime.Value.DateTime);
                    if (day < start || day > end) continue;      // entries that merely overlap the window
                    if (!seen.Add(c.Id.Value)) continue;
                    response.Classes.Add(ToDto(c, site));
                }
            }
            response.Classes = response.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
            return response;
        }, ct);

    /// <summary>A class shoppers can attend: not cancelled and shown to clients.</summary>
    public static bool IsAttendable(MindbodyPublicApi.Models.Class c) => c.IsCanceled != true && c.Active != false;

    public static StudioClassDto ToDto(MindbodyPublicApi.Models.Class c, TimeZoneInfo site) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = StudioGateway.WithSiteOffset(c.StartDateTime!.Value, site),
        EndTime = StudioGateway.WithSiteOffset(c.EndDateTime!.Value, site),
        LocationId = c.Location?.Id,
        Trainer = c.Staff?.Name,
        Capacity = c.MaxCapacity,
        Booked = c.TotalBooked,
    };

    // ------------------------------------------------------------------ session times

    public Task<ListStudioSlotsResponse> ListSlots(Guid correlationId, int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        _gateway.Bounded(async token =>
        {
            if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
            if (from is null || to is null) throw StudioException.BadRequest("'from' and 'to' are required.");
            if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxSlotDays)
                throw StudioException.BadRequest($"The range may cover at most {MaxSlotDays} days.");

            var sessionType = await _gateway.FindAppointmentSessionType(sessionTypeId.Value, token)
                ?? throw StudioException.NotFound($"The studio offers no one-to-one session type {sessionTypeId}.");
            var length = sessionType.DefaultTimeLength;
            if (length is null or <= 0)
                throw StudioException.Unprocessable("The studio gives this session type no length, so its times cannot be listed.");

            var site = await _gateway.GetSiteTimeZone(token);
            var times = await _gateway.Read(t => _gateway.Client.AppointmentApi.GetActiveSessionTimes(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId.Value],
            }, cancellationToken: token), token);

            // The per-type list is always complete; the merged list is the one that is paged.
            var starts = times.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
            var timesOfDay = starts.Select(s => TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t) ? (TimeOnly?)t : null)
                .Where(t => t is not null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

            var response = new ListStudioSlotsResponse(correlationId) { SessionTypeId = sessionTypeId.Value };
            for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
            {
                foreach (var tod in timesOfDay)
                {
                    var wall = day.ToDateTime(tod);
                    response.Slots.Add(new StudioSlotDto
                    {
                        StartTime = StudioGateway.WithSiteOffset(wall, site),
                        EndTime = StudioGateway.WithSiteOffset(wall.AddMinutes(length.Value), site),
                    });
                }
            }
            return response;
        }, ct);

    // ------------------------------------------------------------------ trainers

    public Task<ListStudioTrainersResponse> ListTrainers(Guid correlationId, CancellationToken ct) =>
        _gateway.Bounded(async token =>
        {
            var (staff, truncated) = await _gateway.Walk(
                (limit, offset) => _gateway.Read(t => _gateway.Client.StaffApi.GetStaff(new()
                {
                    SiteId = _gateway.SiteId,
                    Authorization = t,
                    RequestIncludeInactive = true,      // every trainer, not only the active ones
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: token), token),
                r => r.StaffMembers, r => r.PaginationResponse?.TotalResults);

            // Without enough permission Mindbody silently returns a minimal roster with no contact details.
            // That is not "every trainer with all their contact details": refuse rather than return it as complete.
            if (staff.Count > 0 && !staff.Any(s => s.Email is not null || s.MobilePhone is not null || s.HomePhone is not null
                                                   || s.WorkPhone is not null || s.Address is not null))
                throw StudioException.Unavailable("The studio account may not read trainers' contact details.");

            return new ListStudioTrainersResponse(correlationId)
            {
                IsTruncated = truncated,
                Trainers = staff.Where(s => s.Id is not null).Select(s => new StudioTrainerDto
                {
                    Id = s.Id!.Value,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    DisplayName = s.DisplayName ?? s.Name,
                    Active = s.Active,
                    ClassTeacher = s.ClassTeacher,
                    AppointmentInstructor = s.AppointmentInstructor,
                    Email = s.Email,
                    MobilePhone = s.MobilePhone,
                    HomePhone = s.HomePhone,
                    WorkPhone = s.WorkPhone,
                    Address = s.Address,
                    City = s.City,
                    State = s.State,
                    PostalCode = s.PostalCode,
                    Country = s.Country,
                }).ToList(),
            };
        }, ct);
}
