using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features: classes, session times, bookings, cancellations, trainers.</summary>
public partial class StudioService
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int MaxClassDays = 31;
    private const int MaxSlotDays = 92;
    private const int ClassLookAheadDays = 180;
    private static readonly TimeSpan TakeoverAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}(:?\d{2})?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioClientService _clients;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, MindbodyGateway gateway, SiteClock clock, StudioClientService clients, ILogger<StudioService> logger)
    {
        _db = db;
        _gateway = gateway;
        _clock = clock;
        _clients = clients;
        _logger = logger;
    }

    /// <summary>One time budget for a whole request, shared by every call it makes.</summary>
    public static CancellationTokenSource Bound(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ---- feature 1: classes --------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<StudioClassDto>> ListClassesAsync(string? from, string? to, string? identity, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from is null ? today : ParseDate(from, nameof(from));
        var end = to is null ? (from is null ? today.AddDays(7) : start.AddDays(7)) : ParseDate(to, nameof(to));
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxClassDays)
            throw StudioException.BadRequest($"The range can cover at most {MaxClassDays} days.");

        string? clientId = identity is null ? null : await _clients.FindExistingAsync(identity, ct);
        var windowStart = SiteClock.StartOfDay(start, zone);
        var windowEnd = SiteClock.StartOfDay(end.AddDays(1), zone);

        var classes = await FetchClassesAsync(zone, start.AddDays(-1), end.AddDays(1), null, true, clientId, ct);
        var now = _clock.UtcNow;
        return classes
            .Select(c => (Class: c, Start: SiteClock.FromLocal(c.StartDateTime!.Value, zone)))
            .Where(x => x.Start >= windowStart && x.Start < windowEnd && x.Start > now
                        && IsOffered(x.Class, clientId is not null))
            .OrderBy(x => x.Start)
            .Select(x => ToDto(x.Class, zone))
            .ToList();
    }

    private static bool IsOffered(Class c, bool knowsClient)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (knowsClient && c.IsAvailable == false) return false;
        if (c.WebCapacity is 0) return false; // not open to online booking
        if (c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max) return false;
        if (c.WebCapacity is > 0 && c.WebBooked is { } webBooked && webBooked >= c.WebCapacity) return false;
        return true;
    }

    private static bool InTimetable(Class c) => c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null && c.IsCanceled != true;

    private StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var start = SiteClock.FromLocal(c.StartDateTime!.Value, zone);
        var end = SiteClock.FromLocal(c.EndDateTime!.Value, zone);
        int? left = c.MaxCapacity is { } max && c.TotalBooked is { } booked ? Math.Max(0, max - booked) : null;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, SiteClock.Format(start, zone), SiteClock.Format(end, zone),
            c.Staff?.DisplayName ?? c.Staff?.Name, c.Location?.Name, left);
    }

    private Task<List<Class>> FetchClassesAsync(TimeZoneInfo zone, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, bool schedulingWindow, string? clientId, CancellationToken ct) =>
        _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestStartDateTime = SiteClock.DateParam(from, zone),
                RequestEndDateTime = SiteClock.DateParam(to, zone),
                RequestClassIds = ids,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse?.TotalResults);
        }, 50, ct);

    // ---- feature 2: session times --------------------------------------------------------------------------------

    public async Task<IReadOnlyList<StudioSlotDto>> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null)
            throw StudioException.BadRequest("sessionTypeId is required.");
        if (from is null || to is null)
            throw StudioException.BadRequest("'from' and 'to' are required.");
        var start = ParseDate(from, nameof(from));
        var end = ParseDate(to, nameof(to));
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxSlotDays)
            throw StudioException.BadRequest($"The range can cover at most {MaxSlotDays} days.");

        var zone = await _clock.ZoneAsync(ct);
        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength
            ?? throw StudioException.Unprocessable("This session type has no length configured in the studio.");

        var times = await ActiveStartTimesAsync(sessionTypeId.Value, ct);
        var now = _clock.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var local = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                if (zone.IsInvalidTime(local)) continue; // does not exist on a spring-forward day
                var instant = SiteClock.FromLocal(local, zone);
                if (instant <= now) continue;
                slots.Add(new StudioSlotDto(SiteClock.Format(instant, zone), SiteClock.Format(instant.AddMinutes(minutes), zone)));
            }
        }

        return slots;
    }

    private async Task<List<TimeSpan>> ActiveStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.CallAsync((auth, t) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = auth,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: t), false, ct);

        // The per-type list is complete and unpaged; the top-level list is a paged merge of every type.
        var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        if (entry is null)
            throw StudioException.Unprocessable("The studio returned no start times for this session type.");

        var times = new SortedSet<TimeSpan>();
        foreach (var text in entry.ActiveSessionTimes ?? [])
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) && span >= TimeSpan.Zero && span < TimeSpan.FromDays(1))
                times.Add(span);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                times.Add(dt.DateTime.TimeOfDay);
            else
                throw StudioException.Unprocessable("The studio returned a start time in an unreadable form.");
        }

        return times.ToList();
    }

    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, 20, ct);

        var type = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null)
            throw StudioException.NotFound("There is no such session type.");
        if (!Equals(type.Type, Type1.Appointment))
            throw StudioException.BadRequest("That session type is not a one-to-one session.");
        return type;
    }

    // ---- feature 5: trainers -------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<StudioTrainerDto>> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, 50, ct);

        var trainers = staff.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();
        if (trainers.Count > 0 && trainers.All(s => string.IsNullOrWhiteSpace(s.Email) && string.IsNullOrWhiteSpace(s.MobilePhone)
                && string.IsNullOrWhiteSpace(s.HomePhone) && string.IsNullOrWhiteSpace(s.WorkPhone)))
            _logger.LogWarning("No trainer has any contact detail; the studio login may lack permission to view staff details");

        return trainers.Select(s => new StudioTrainerDto(
            s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active == true,
            s.ClassTeacher == true, s.AppointmentInstructor == true,
            s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl)).ToList();
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private static DateOnly ParseDate(string text, string name)
    {
        var part = text.Trim();
        if (part.Length > 10 && part[10] == 'T') part = part[..10];
        if (!DateOnly.TryParseExact(part, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw StudioException.BadRequest($"'{name}' must be a date in the form yyyy-MM-dd.");
        return date;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
