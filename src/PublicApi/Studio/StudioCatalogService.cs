using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The read side: classes, session start times and trainers.</summary>
public class StudioCatalogService
{
    /// <summary>Most slots one answer carries; beyond it the answer says it is cut short.</summary>
    public const int MaxSlots = 20000;

    private readonly StudioGateway _gateway;
    private readonly StudioReference _reference;

    public StudioCatalogService(StudioGateway gateway, StudioReference reference)
    {
        _gateway = gateway;
        _reference = reference;
    }

    // ---------------------------------------------------------------- classes

    /// <summary>Can a shopper still attend this class? One rule, used by the list and by booking.</summary>
    public static bool IsAttendable(Class c, TimeZoneInfo zone, DateTimeOffset now, out string? reason)
    {
        reason = null;
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) { reason = "The class has no schedule."; return false; }
        if (c.IsCanceled == true) { reason = "The class is cancelled."; return false; }
        if (c.Active != true) { reason = "The class is not open to shoppers."; return false; }
        var start = StudioReference.FromSiteLocal(c.StartDateTime.Value, zone);
        if (start <= now) { reason = "The class has already started."; return false; }
        var window = c.BookingWindow;
        if (window?.StartDateTime is { } open && StudioReference.FromSiteLocal(open, zone) > now)
        { reason = "Booking for this class is not open yet."; return false; }
        if (window?.EndDateTime is { } close && StudioReference.FromSiteLocal(close, zone) < now)
        { reason = "Booking for this class has closed."; return false; }
        if (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max && c.IsWaitlistAvailable != true)
        { reason = "The class is full."; return false; }
        return true;
    }

    public static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        ClassId = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = string.IsNullOrWhiteSpace(c.ClassDescription?.Description) ? null : c.ClassDescription!.Description,
        StartTime = StudioReference.FromSiteLocal(c.StartDateTime!.Value, zone),
        EndTime = StudioReference.FromSiteLocal(c.EndDateTime!.Value, zone),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        // display name only; never contact details, and never the people booked into the class
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsRemaining = c.MaxCapacity is int m && c.TotalBooked is int b ? Math.Max(0, m - b) : null,
        WaitlistAvailable = c.IsWaitlistAvailable == true,
    };

    /// <summary>Classes whose date falls in the window, as the studio's local calendar days.</summary>
    public async Task<(List<Class> Classes, bool Truncated)> GetClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? classIds = null)
    {
        var zone = await _reference.GetZoneAsync();
        var (items, truncated, _) = await _gateway.PageAsync("GetClasses",
            (auth, limit, offset, ct) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestStartDateTime = StudioReference.DateRequest(from, zone),
                RequestEndDateTime = StudioReference.DateRequest(to, zone),
                RequestHideCanceledClasses = true,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.Classes, r => r.PaginationResponse);
        return (items, truncated);
    }

    public async Task<StudioListResponse<StudioClassDto>> ListClassesAsync(DateOnly? from, DateOnly? to, Guid correlationId)
    {
        var zone = await _reference.GetZoneAsync();
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var (classes, truncated) = await GetClassesAsync(start, end);
        var response = new StudioListResponse<StudioClassDto>(correlationId) { Truncated = truncated };
        foreach (var c in classes)
        {
            if (!IsAttendable(c, zone, now, out _)) continue;
            var local = DateOnly.FromDateTime(c.StartDateTime!.Value.DateTime);
            if (local < start || local > end) continue;
            response.Items.Add(ToDto(c, zone));
        }
        response.Items = response.Items.OrderBy(i => i.StartTime).ToList();
        return response;
    }

    // ---------------------------------------------------------------- session times

    public async Task<StudioListResponse<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, Guid correlationId)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        var type = await RequireSessionTypeAsync(sessionTypeId);
        var length = type.DefaultTimeLength;
        if (length is null or <= 0)
            throw StudioException.Conflict("The session type has no default length, so end times cannot be given.");

        var zone = await _reference.GetZoneAsync();

        // The grid is times of day (it carries no date), the same every day.
        var response = await _gateway.CallAsync("GetActiveSessionTimes", (auth, ct) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct));

        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes ?? [];
        var times = new List<TimeOnly>();
        foreach (var text in raw)
        {
            if (!TimeOnly.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var t))
                throw new StudioException(502, "The studio sent a session time we could not read.");
            times.Add(t);
        }
        times.Sort();

        var result = new StudioListResponse<StudioSlotDto>(correlationId);
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                if (result.Items.Count >= MaxSlots) { result.Truncated = true; return result; }
                var wall = day.ToDateTime(t);
                if (zone.IsInvalidTime(wall)) continue; // does not exist on a spring-forward day
                var start = StudioReference.FromSiteLocal(wall, zone);
                result.Items.Add(new StudioSlotDto { StartTime = start, EndTime = start.AddMinutes(length.Value) });
            }
        }
        return result;
    }

    public async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId)
    {
        var types = await _reference.GetSessionTypesAsync();
        var type = types.Items.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null)
            throw types.IsComplete
                ? StudioException.NotFound($"Session type {sessionTypeId} is not offered by the studio.")
                : StudioException.Unavailable("The studio's session types could not be listed completely.");
        return type;
    }

    // ---------------------------------------------------------------- trainers

    public async Task<StudioListResponse<StudioTrainerDto>> ListTrainersAsync(Guid correlationId)
    {
        var (staff, truncated, _) = await _gateway.PageAsync("GetStaff",
            (auth, limit, offset, ct) => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.StaffMembers, r => r.PaginationResponse);

        var response = new StudioListResponse<StudioTrainerDto>(correlationId) { Truncated = truncated };
        foreach (var s in staff)
        {
            if (s.Id is null) continue;
            response.Items.Add(new StudioTrainerDto
            {
                Id = s.Id.Value,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
                Active = s.Active == true,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
            });
        }
        return response;
    }
}
