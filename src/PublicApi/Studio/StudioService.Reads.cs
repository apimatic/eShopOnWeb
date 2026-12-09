using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using AppointmentReq = MindbodyPublicApi.Requests.AppointmentApi;
using ClassReq = MindbodyPublicApi.Requests.ClassApi;
using StaffReq = MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    // ------------------------------------------------------------------ feature 1: classes

    public async Task<StudioClassListDto> ListClasses(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _gateway.GetSiteZone(ct);
        var now = _time.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var first = from ?? today;
        var last = to ?? (from is null ? today.AddDays(7) : first.AddDays(7));
        if (last < first) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var (classes, truncated) = await FetchClasses(null, first, last, ct);
        var items = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!IsBookableByShopper(c, now, zone)) continue;
            var dto = await ToDto(c, ct);
            var localDay = DateOnly.FromDateTime(dto.StartTime.DateTime);
            if (localDay < first || localDay > last) continue;
            items.Add(dto);
        }
        return new StudioClassListDto(items.OrderBy(i => i.StartTime).ToList(), truncated);
    }

    /// <summary>Classes in a date range (or one class id), every page walked.</summary>
    private async Task<(List<MindbodyPublicApi.Models.Class> Items, bool Truncated)> FetchClasses(
        int? classId, DateOnly first, DateOnly last, CancellationToken ct)
    {
        return await StudioGateway.Walk<MindbodyPublicApi.Models.Class>(async offset =>
        {
            var r = await _gateway.Call(a => _gateway.Client.ClassApi.GetClasses(new ClassReq.GetClassesOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                RequestStartDateTime = StudioGateway.DateParam(first),
                RequestEndDateTime = StudioGateway.DateParam(last),
                RequestClassIds = classId is null ? null : [classId.Value],
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = classId is null ? true : null,
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    /// <summary>
    /// The classes a shopper can attend: on the timetable for consumers, not cancelled, not full, not past,
    /// and inside the scheduling window when the class has one.
    /// </summary>
    private static bool IsBookableByShopper(MindbodyPublicApi.Models.Class c, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active != true || c.IsAvailable == false || IsFull(c)) return false;
        if (StudioGateway.LocalToInstant(c.StartDateTime.Value.DateTime, zone) <= now) return false;
        if (c.BookingWindow is { StartDateTime: { } ws, EndDateTime: { } we }
            && (now < StudioGateway.LocalToInstant(ws.DateTime, zone) || now > StudioGateway.LocalToInstant(we.DateTime, zone)))
            return false;
        return true;
    }

    internal static bool IsFull(MindbodyPublicApi.Models.Class c)
    {
        if (c.MaxCapacity is { } max && (c.TotalBooked ?? 0) >= max) return true;
        if (c.WebCapacity is > 0 and var web && (c.WebBooked ?? 0) >= web) return true;
        return false;
    }

    private async Task<StudioClassDto> ToDto(MindbodyPublicApi.Models.Class c, CancellationToken ct)
    {
        var start = await _gateway.FromWire(c.StartDateTime!.Value, ct);
        var end = await _gateway.FromWire(c.EndDateTime!.Value, ct);
        var zone = await _gateway.GetSiteZone(ct);
        int? left = null;
        if (c.MaxCapacity is { } max) left = Math.Max(0, max - (c.TotalBooked ?? 0));
        if (c.WebCapacity is > 0 and var web) left = Math.Min(left ?? int.MaxValue, Math.Max(0, web - (c.WebBooked ?? 0)));
        var trainer = c.Staff is null ? null : (c.Staff.DisplayName ?? c.Staff.Name ?? $"{c.Staff.FirstName} {c.Staff.LastName}".Trim());
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name,
            TimeZoneInfo.ConvertTime(start, zone), TimeZoneInfo.ConvertTime(end, zone),
            c.Location?.Id, c.Location?.Name, trainer, left);
    }

    // ------------------------------------------------------------------ feature 2: session times

    public async Task<IEnumerable<StudioSlotDto>> ListSlots(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        var type = await RequireAppointmentType(sessionTypeId, ct);
        if (type.DefaultTimeLength is not > 0)
            throw StudioException.Unavailable("The studio has not set a length for this session type.", "studio_incomplete");

        var response = await _gateway.Call(a => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new AppointmentReq.GetActiveSessionTimesOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct), ct);

        // the per-type list is the full set (the merged list is paged)
        var strings = response.SessionTypeActiveSessionTimes?
            .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = new List<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else throw StudioException.Unavailable("The studio sent a start time that could not be read.", "studio_unreadable");
        }
        times.Sort();
        var zone = await _gateway.GetSiteZone(ct);
        return ExpandSlots(from, to, times, type.DefaultTimeLength!.Value, zone, ct);
    }

    private static IEnumerable<StudioSlotDto> ExpandSlots(DateOnly from, DateOnly to, List<TimeOnly> times, int minutes,
        TimeZoneInfo zone, CancellationToken ct)
    {
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var t in times)
            {
                var wall = day.ToDateTime(t, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(wall)) continue;                      // does not exist on a spring-forward day
                var start = StudioGateway.LocalToInstant(wall, zone);
                var end = TimeZoneInfo.ConvertTime(start.AddMinutes(minutes), zone);
                yield return new StudioSlotDto(start, end);
            }
            if (day == DateOnly.MaxValue) yield break;
        }
    }

    private async Task<SessionType> RequireAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var types = await _gateway.GetSessionTypes(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null || type.Type != Type1.Appointment)
            throw StudioException.NotFound("That is not a session type shoppers can book.", "unknown_session_type");
        return type;
    }

    // ------------------------------------------------------------------ feature 5: trainers

    public async Task<StudioTrainerListDto> ListTrainers(CancellationToken ct)
    {
        var (staff, truncated) = await StudioGateway.Walk<Staff>(async offset =>
        {
            var r = await _gateway.Call(a => _gateway.Client.StaffApi.GetStaff(new StaffReq.GetStaffOperationRequest
            {
                SiteId = a.SiteId, Authorization = a.Token, RequestLimit = StudioGateway.PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var trainers = staff.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();
        // without the privilege to see staff contact details Mindbody silently omits them
        if (trainers.Count > 0 && trainers.All(s => s.Email is null && s.MobilePhone is null && s.HomePhone is null
                && s.WorkPhone is null && s.Address is null))
            throw StudioException.Unavailable("The studio account is not allowed to see staff contact details.", "studio_permission");
        var items = trainers.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email,
            s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
            s.ClassTeacher == true, s.AppointmentInstructor == true)).ToList();
        return new StudioTrainerListDto(items, truncated);
    }
}
