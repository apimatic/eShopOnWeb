using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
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

/// <summary>The studio features: classes, session times, bookings, cancellations and the staff views.</summary>
public class StudioService
{
    /// <summary>Total time one request may spend; every Mindbody call and every wait shares it.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    private const int CHUNK_DAYS = 31;
    private const int MAX_LIST_DAYS = 366;
    private const int MAX_SLOT_DAYS = 732;
    private const int LOOKAHEAD_DAYS = 366;

    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly MindbodyGateway _gw;
    private readonly StudioSiteContext _site;
    private readonly StudioClientRegistry _clients;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, StudioSiteContext site, StudioClientRegistry clients, ClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _site = site;
        _clients = clients;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    private static CancellationTokenSource Budget() => new(RequestBudget);

    // =============================================================================================
    // 1. Classes
    // =============================================================================================

    public async Task<object> ListClassesAsync(string? userName, DateOnly? from, DateOnly? to)
    {
        using var cts = Budget();
        var ct = cts.Token;
        var tz = await _site.GetTimeZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
        var start = from ?? today;
        var end = to ?? (from ?? today).AddDays(7);
        if (from is null && to is not null) start = today;
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MAX_LIST_DAYS)
            throw new StudioException(400, $"The range may cover at most {MAX_LIST_DAYS} days.");

        string? clientId = null;
        if (userName != null) clientId = (await _clients.FindAsync(userName, ct))?.MindbodyClientId;

        var (classes, complete) = await FetchClassesAsync(start, end, hideCancelled: true, schedulingWindow: true, clientId, null, tz, ct);
        var now = DateTimeOffset.UtcNow;
        var visible = classes
            .Where(c => IsAttendable(c, now, tz))
            .Select(c => (Class: c, Start: StudioSiteContext.FromProvider(c.StartDateTime!.Value, tz)))
            .Where(x => DateOnly.FromDateTime(x.Start.DateTime) >= start && DateOnly.FromDateTime(x.Start.DateTime) <= end)
            .OrderBy(x => x.Start)
            .Select(x => Describe(x.Class, tz))
            .ToList();
        return new { from = start.ToString("yyyy-MM-dd"), to = end.ToString("yyyy-MM-dd"), complete, classes = visible };
    }

    /// <summary>A class shoppers can attend: running, open to online booking, with room, still to come.</summary>
    private static bool IsAttendable(Class c, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (c.IsAvailable == false) return false;
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked >= c.MaxCapacity) return false;
        if (c.WebCapacity.HasValue && (c.WebCapacity <= 0 || (c.WebBooked ?? 0) >= c.WebCapacity)) return false;
        return StudioSiteContext.FromProvider(c.StartDateTime.Value, tz) > nowUtc;
    }

    private static object Describe(Class c, TimeZoneInfo tz)
    {
        var start = StudioSiteContext.FromProvider(c.StartDateTime!.Value, tz);
        var end = StudioSiteContext.FromProvider(c.EndDateTime!.Value, tz);
        int? left = null;
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue) left = Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value);
        if (c.WebCapacity.HasValue && c.WebBooked.HasValue)
        {
            var web = Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value);
            left = left.HasValue ? Math.Min(left.Value, web) : web;
        }
        return new
        {
            id = c.Id,
            name = c.ClassDescription?.Name,
            startTime = StudioSiteContext.Iso(start),
            endTime = StudioSiteContext.Iso(end),
            location = c.Location == null ? null : new { id = c.Location.Id, name = c.Location.Name },
            trainer = c.Staff == null ? null : new { id = c.Staff.Id, name = c.Staff.DisplayName ?? c.Staff.Name },
            spacesLeft = left,
        };
    }

    /// <summary>Reads classes for a range of site-local dates, 31 days per call, paging each call to its end.</summary>
    private async Task<(List<Class> Classes, bool Complete)> FetchClassesAsync(DateOnly start, DateOnly end, bool hideCancelled,
        bool schedulingWindow, string? clientId, IReadOnlyList<int>? classIds, TimeZoneInfo tz, CancellationToken ct,
        bool stopAtFirstHit = false)
    {
        var all = new Dictionary<int, Class>();
        var complete = true;
        for (var chunkStart = start; chunkStart <= end; chunkStart = chunkStart.AddDays(CHUNK_DAYS))
        {
            var chunkEnd = chunkStart.AddDays(CHUNK_DAYS - 1) < end ? chunkStart.AddDays(CHUNK_DAYS - 1) : end;
            var (items, ok) = await Paging.AllAsync<Class>(async (off, lim) =>
            {
                var r = await _gw.CallAsync(t => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    // The API compares only the calendar date, and the SDK sends instants as UTC.
                    RequestStartDateTime = StudioSiteContext.QueryDate(chunkStart, tz),
                    RequestEndDateTime = StudioSiteContext.QueryDate(chunkEnd, tz),
                    RequestHideCanceledClasses = hideCancelled,
                    RequestSchedulingWindow = schedulingWindow,
                    RequestClientId = clientId,
                    RequestClassIds = classIds,
                    RequestLimit = lim,
                    RequestOffset = off,
                }, cancellationToken: ct), false, ct);
                return (r.Classes, r.PaginationResponse?.TotalResults);
            }, ct);
            complete &= ok;
            foreach (var c in items)
                if (c.Id.HasValue) all[c.Id.Value] = c;
            if (stopAtFirstHit && all.Count > 0) break;
        }
        return (all.Values.ToList(), complete);
    }

    // =============================================================================================
    // 2. Session times
    // =============================================================================================

    public async Task<object> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to)
    {
        using var cts = Budget();
        var ct = cts.Token;
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MAX_SLOT_DAYS)
            throw new StudioException(400, $"The range may cover at most {MAX_SLOT_DAYS} days.");

        var type = await _site.RequireSessionTypeAsync(sessionTypeId, ct);
        var tz = await _site.GetTimeZoneAsync(ct);
        var starts = await ActiveStartTimesAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        var slots = new List<object>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in starts)
            {
                var wall = day.ToDateTime(time);
                if (tz.IsInvalidTime(wall)) continue; // a time the clock skips on a DST change
                var s = StudioSiteContext.FromSiteLocal(wall, tz);
                var e = StudioSiteContext.FromSiteLocal(wall + length, tz);
                slots.Add(new { startTime = StudioSiteContext.Iso(s), endTime = StudioSiteContext.Iso(e) });
            }
        }
        return new { sessionTypeId, name = type.Name, from = from.ToString("yyyy-MM-dd"), to = to.ToString("yyyy-MM-dd"), complete = true, slots };
    }

    /// <summary>The start times of the day for a session type (business-hours increments, not trainer availability).</summary>
    private async Task<List<TimeOnly>> ActiveStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var raw = new List<string>();
        var perType = false;
        var offset = 0;
        for (var page = 0; page < Paging.MAX_PAGES; page++)
        {
            var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLimit = Paging.PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct), false, ct);

            // The per-type list is the complete set and is not paged: it is on every page.
            var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
            if (entry?.ActiveSessionTimes != null)
            {
                raw.AddRange(entry.ActiveSessionTimes);
                perType = true;
                break;
            }
            var items = r.ActiveSessionTimes ?? [];
            raw.AddRange(items);
            offset += items.Count;
            if (items.Count == 0 || (r.PaginationResponse?.TotalResults is { } total && offset >= total)) break;
        }
        _ = perType;
        var times = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else _logger.LogWarning("Ignoring an unreadable session start time");
        }
        return times.ToList();
    }

    // =============================================================================================
    // 3. Book
    // =============================================================================================

    public async Task<StudioResult> BookClassAsync(string userName, ClassBookingRequest req)
    {
        using var cts = Budget();
        var ct = cts.Token;
        if (req.ClassId is not { } classId || classId <= 0) throw new StudioException(400, "classId is required.");
        var clientId = await _clients.EnsureClientAsync(userName, req, ct);
        return await BookClassForClientAsync(userName, clientId, classId, admin: false, ct);
    }

    public async Task<StudioResult> AdminBookClassAsync(AdminClassBookingRequest req)
    {
        using var cts = Budget();
        var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(req.ShopperUserName)) throw new StudioException(400, "shopperUserName is required.");
        if (req.ClassId is not { } classId || classId <= 0) throw new StudioException(400, "classId is required.");
        var shopper = req.ShopperUserName.Trim();
        var user = await _users.FindByNameAsync(shopper) ?? throw new StudioException(404, $"No shopper '{shopper}' exists.");
        var client = await _clients.FindAsync(user.UserName!, ct)
            ?? throw new StudioException(409, $"Shopper '{shopper}' is not a studio client yet; they become one with their first booking in the app.");
        return await BookClassForClientAsync(user.UserName!, client.MindbodyClientId, classId, admin: true, ct);
    }

    private async Task<StudioResult> BookClassForClientAsync(string userName, string clientId, int classId, bool admin, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        return await _claims.RunAsync(ClassBookingKey(userName, classId), async () =>
        {
            var cls = await FindClassAsync(classId, admin, clientId, tz, ct);
            var now = DateTimeOffset.UtcNow;
            if (cls == null) throw new StudioException(404, $"Class {classId} was not found in the timetable.");
            if (cls.IsCanceled == true) throw new StudioException(409, "This class has been cancelled.");
            var start = StudioSiteContext.FromProvider(cls.StartDateTime!.Value, tz);
            if (start <= now) throw new StudioException(409, "This class has already started.");
            if (!admin && !IsAttendable(cls, now, tz))
                throw new StudioException(409, "This class is not open for booking (it is full, not offered online, or not available to you).");

            // Reconcile first: a retry of a booking that already landed is a success, not an error.
            var already = await FindVisitForClassAsync(clientId, cls, tz, ct);
            if (already != null) return ClassBooked(already.Id!.Value, cls, tz);

            try
            {
                var res = await _gw.CallAsync(t => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        BookAsDropIn = true, // a place in this class, not enrolment in a whole course
                        SendEmail = true,
                    },
                }, MindbodyGateway.WriteOptions, ct), true, ct);
                if (res.Visit?.WaitlistEntryId != null)
                    throw new StudioException(409, "The class filled up; you were not booked.");
                if (res.Visit?.Id is { } bookingId) return ClassBooked(bookingId, cls, tz);
                throw new StudioUnknownOutcomeException("The studio system did not return the booking.");
            }
            catch (StudioException ex) when (ex.StatusCode >= 400)
            {
                // Settle an unknown outcome, or a refusal because the booking already exists, by re-reading.
                var landed = await FindVisitForClassAsync(clientId, cls, tz, CancellationToken.None);
                if (landed != null) return ClassBooked(landed.Id!.Value, cls, tz);
                throw;
            }
        }, ct);
    }

    private static string ClassBookingKey(string userName, int classId) => $"class-booking:{userName}:{classId}";

    private static StudioResult ClassBooked(long bookingId, Class cls, TimeZoneInfo tz) => new(201, StudioJson.Serialize(new
    {
        bookingId,
        classId = cls.Id,
        name = cls.ClassDescription?.Name,
        startTime = StudioSiteContext.Iso(StudioSiteContext.FromProvider(cls.StartDateTime!.Value, tz)),
        endTime = StudioSiteContext.Iso(StudioSiteContext.FromProvider(cls.EndDateTime!.Value, tz)),
    }));

    /// <summary>Looks a class up by id anywhere in the timetable (from today, up to a year ahead).</summary>
    private async Task<Class?> FindClassAsync(int classId, bool admin, string? clientId, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
        var (classes, _) = await FetchClassesAsync(today, today.AddDays(LOOKAHEAD_DAYS), hideCancelled: false,
            schedulingWindow: false, clientId, [classId], tz, ct, stopAtFirstHit: true);
        return classes.FirstOrDefault(c => c.Id == classId);
    }

    private static bool IsCancelledVisit(Visit v) => v.LateCancelled == true || v.Action == Action1.Removed;

    private async Task<Visit?> FindVisitForClassAsync(string clientId, Class cls, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(StudioSiteContext.FromProvider(cls.StartDateTime!.Value, tz).DateTime);
        var visits = await ReadVisitsAsync(clientId, day, day, ct);
        return visits.FirstOrDefault(v => v.ClassId == cls.Id && v.Id.HasValue && !IsCancelledVisit(v));
    }

    private async Task<List<Visit>> ReadVisitsAsync(string clientId, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        var (visits, complete) = await Paging.AllAsync<Visit>(async (off, lim) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                // Both dates, always: otherwise both default to today.
                RequestStartDate = StudioSiteContext.QueryDate(start, tz),
                RequestEndDate = StudioSiteContext.QueryDate(end, tz),
                RequestLimit = lim,
                RequestOffset = off,
            }, cancellationToken: ct), false, ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!complete) throw new StudioException(503, "Your bookings could not be fully read; try again shortly.");
        return visits;
    }

    public async Task<StudioResult> BookAppointmentAsync(string userName, AppointmentBookingRequest req)
    {
        using var cts = Budget();
        var ct = cts.Token;
        if (req.SessionTypeId is not { } sessionTypeId || sessionTypeId <= 0) throw new StudioException(400, "sessionTypeId is required.");
        if (string.IsNullOrWhiteSpace(req.StartTime)) throw new StudioException(400, "startTime is required.");
        if (!HasOffset.IsMatch(req.StartTime.Trim())
            || !DateTimeOffset.TryParse(req.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var requested))
            throw new StudioException(400, "startTime must be an ISO-8601 date-time with its UTC offset, as returned by /api/studio/slots.");

        var type = await _site.RequireSessionTypeAsync(sessionTypeId, ct);
        var tz = await _site.GetTimeZoneAsync(ct);
        var wall = TimeZoneInfo.ConvertTime(requested, tz).DateTime;
        if (StudioSiteContext.FromSiteLocal(wall, tz) <= DateTimeOffset.UtcNow)
            throw new StudioException(409, "That time has already passed.");

        var starts = await ActiveStartTimesAsync(sessionTypeId, ct);
        if (!starts.Contains(TimeOnly.FromDateTime(wall)))
            throw new StudioException(409, "That is not a start time for this session type.");

        var clientId = await _clients.EnsureClientAsync(userName, req, ct);
        var day = DateOnly.FromDateTime(wall);
        var key = $"appt-booking:{userName}:{sessionTypeId}:{StudioSiteContext.FromSiteLocal(wall, tz).UtcDateTime:yyyyMMddTHHmm}";

        return await _claims.RunAsync(key, async () =>
        {
            var existing = await FindAppointmentAsync(clientId, day, sessionTypeId, wall, tz, ct);
            if (existing != null) return AppointmentBooked(existing, tz, type.Name);

            // The time must be one the studio actually has bookable (a trainer is free), at a location it offers.
            var bookable = await FindBookableAsync(sessionTypeId, wall, req.LocationId, req.StaffId, tz, ct)
                ?? throw new StudioException(409, "No trainer is free for that session at that time.");

            try
            {
                var res = await _gw.CallAsync(t => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = bookable.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = bookable.Staff!.Id,
                        // Mindbody reads the wall-clock digits of a body time as site-local and ignores the offset.
                        StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero),
                        SendEmail = true,
                    },
                }, MindbodyGateway.WriteOptions, ct), true, ct);
                if (res.Appointment?.Id == null) throw new StudioUnknownOutcomeException("The studio system did not return the booking.");
                return AppointmentBooked(res.Appointment, tz, type.Name, wall, type.DefaultTimeLength);
            }
            catch (StudioException ex) when (ex.StatusCode >= 400)
            {
                var landed = await FindAppointmentAsync(clientId, day, sessionTypeId, wall, tz, CancellationToken.None);
                if (landed != null) return AppointmentBooked(landed, tz, type.Name);
                throw;
            }
        }, ct);
    }

    /// <summary>
    /// The booked time is the one that was asked for (the write's own answer is not used for times: it is not
    /// reliably in site-local form); a booking found by re-reading carries the provider's site-local times.
    /// </summary>
    private static StudioResult AppointmentBooked(Appointment a, TimeZoneInfo tz, string? name = null, DateTime? askedWall = null, int? minutes = null)
    {
        DateTimeOffset? start = askedWall.HasValue
            ? StudioSiteContext.FromSiteLocal(askedWall.Value, tz)
            : a.StartDateTime.HasValue ? StudioSiteContext.FromProvider(a.StartDateTime.Value, tz) : null;
        DateTimeOffset? end = askedWall.HasValue
            ? StudioSiteContext.FromSiteLocal(askedWall.Value + TimeSpan.FromMinutes(a.Duration ?? minutes ?? 60), tz)
            : a.EndDateTime.HasValue ? StudioSiteContext.FromProvider(a.EndDateTime.Value, tz) : null;
        return new(201, StudioJson.Serialize(new
        {
            bookingId = a.Id,
            sessionTypeId = a.SessionTypeId,
            name,
            staffId = a.StaffId,
            locationId = a.LocationId,
            startTime = start == null ? null : StudioSiteContext.Iso(start.Value),
            endTime = end == null ? null : StudioSiteContext.Iso(end.Value),
        }));
    }

    private static bool IsCancelledAppointment(Appointment a) => a.Status == Status.Cancelled || a.Status == Status.LateCancelled;

    private async Task<Appointment?> FindAppointmentAsync(string clientId, DateOnly day, int sessionTypeId, DateTime wall,
        TimeZoneInfo tz, CancellationToken ct)
    {
        var list = await ReadAppointmentsAsync(clientId, day, day, null, ct);
        return list.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime.HasValue
            && StudioSiteContext.FromProvider(a.StartDateTime.Value, tz).DateTime == wall && !IsCancelledAppointment(a));
    }

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, DateOnly start, DateOnly end, int? appointmentId, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        var (items, complete) = await Paging.AllAsync<Appointment>(async (off, lim) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestAppointmentIds = appointmentId.HasValue ? [appointmentId.Value] : null,
                RequestStartDate = StudioSiteContext.QueryDate(start, tz),
                RequestEndDate = StudioSiteContext.QueryDate(end, tz),
                RequestLimit = lim,
                RequestOffset = off,
            }, cancellationToken: ct), false, ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!complete) throw new StudioException(503, "Your bookings could not be fully read; try again shortly.");
        return items;
    }

    private async Task<Availability?> FindBookableAsync(int sessionTypeId, DateTime wall, int? locationId, long? staffId,
        TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var (items, _) = await Paging.AllAsync<Availability>(async (off, lim) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = StudioSiteContext.QueryDate(day, tz),
                RequestEndDate = StudioSiteContext.QueryDate(day, tz),
                RequestLocationIds = locationId.HasValue ? [locationId.Value] : null,
                RequestStaffIds = staffId.HasValue ? [staffId.Value] : null,
                RequestLimit = lim,
                RequestOffset = off,
            }, cancellationToken: ct), false, ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);
        return items.FirstOrDefault(a =>
            a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null
            && StudioSiteContext.FromProvider(a.StartDateTime.Value, tz).DateTime <= wall
            && wall <= StudioSiteContext.FromProvider(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, tz).DateTime);
    }

    // =============================================================================================
    // 4. Cancel
    // =============================================================================================

    public async Task<StudioResult> CancelClassBookingAsync(string userName, long bookingId)
    {
        using var cts = Budget();
        var ct = cts.Token;
        var client = await _clients.FindAsync(userName, ct) ?? throw new StudioException(404, "Booking not found.");
        var tz = await _site.GetTimeZoneAsync(ct);

        return await _claims.RunAsync($"class-cancel:{userName}:{bookingId}", async () =>
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
            var visits = await ReadVisitsAsync(client.MindbodyClientId, today.AddDays(-1), today.AddDays(LOOKAHEAD_DAYS), ct);
            // Not found and not yours look the same: nothing is revealed about other shoppers' bookings.
            var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClientId == client.MindbodyClientId)
                ?? throw new StudioException(404, "Booking not found.");
            if (IsCancelledVisit(visit)) return Cancelled(bookingId, visit.LateCancelled == true);
            if (visit.ClassId is not { } classId || visit.StartDateTime is not { } vstart)
                throw new StudioException(503, "The booking could not be read.");

            var start = StudioSiteContext.FromProvider(vstart, tz);
            if (start <= DateTimeOffset.UtcNow) throw new StudioException(409, "This class has already started.");

            var day = DateOnly.FromDateTime(start.DateTime);
            var (classes, _) = await FetchClassesAsync(day, day, false, false, client.MindbodyClientId, [classId], tz, ct);
            var offset = classes.FirstOrDefault(c => c.Id == classId)?.ClassDescription?.Program?.CancelOffset ?? 0;
            var late = DateTimeOffset.UtcNow >= start - TimeSpan.FromMinutes(offset);

            try
            {
                await _gw.CallAsync(t => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = classId,
                        ClientId = client.MindbodyClientId,
                        VisitId = checked((int)bookingId),
                        LateCancel = late,
                        SendEmail = true,
                    },
                }, MindbodyGateway.WriteOptions, ct), true, ct);
            }
            catch (StudioException ex) when (ex.StatusCode >= 400)
            {
                // Unknown outcome: did the cancellation land?
                var after = (await ReadVisitsAsync(client.MindbodyClientId, day, day, CancellationToken.None)).FirstOrDefault(v => v.Id == bookingId);
                if (after != null && !IsCancelledVisit(after)) throw;
            }

            // The shopper may book this class again later: the old booking claim must not refuse it.
            await _claims.ForgetAsync(ClassBookingKey(userName, classId));
            return Cancelled(bookingId, late);
        }, ct);
    }

    public async Task<StudioResult> CancelAppointmentBookingAsync(string userName, long bookingId)
    {
        using var cts = Budget();
        var ct = cts.Token;
        var client = await _clients.FindAsync(userName, ct) ?? throw new StudioException(404, "Booking not found.");
        var tz = await _site.GetTimeZoneAsync(ct);
        if (bookingId <= 0 || bookingId > int.MaxValue) throw new StudioException(404, "Booking not found.");

        return await _claims.RunAsync($"appt-cancel:{userName}:{bookingId}", async () =>
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
            var list = await ReadAppointmentsAsync(client.MindbodyClientId, today.AddDays(-1), today.AddDays(LOOKAHEAD_DAYS), (int)bookingId, ct);
            var appt = list.FirstOrDefault(a => a.Id == bookingId && a.ClientId == client.MindbodyClientId)
                ?? throw new StudioException(404, "Booking not found.");
            if (IsCancelledAppointment(appt)) return Cancelled(bookingId, appt.Status == Status.LateCancelled);
            if (appt.StartDateTime is not { } astart) throw new StudioException(503, "The booking could not be read.");

            var start = StudioSiteContext.FromProvider(astart, tz);
            if (start <= DateTimeOffset.UtcNow) throw new StudioException(409, "This session has already started.");

            var offset = 0;
            if (appt.ProgramId is { } programId)
            {
                var programs = await _gw.CallAsync(t => _gw.Client.SiteApi.GetPrograms(new GetProgramsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    RequestProgramIds = [programId],
                }, cancellationToken: ct), false, ct);
                offset = programs.Programs?.FirstOrDefault(p => p.Id == programId)?.CancelOffset ?? 0;
            }
            var late = DateTimeOffset.UtcNow >= start - TimeSpan.FromMinutes(offset);

            try
            {
                await _gw.CallAsync(t => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest
                    {
                        AppointmentId = bookingId,
                        Execute = late ? "latecancel" : "cancel",
                        SendEmail = true,
                    },
                }, MindbodyGateway.WriteOptions, ct), true, ct);
            }
            catch (StudioException ex) when (ex.StatusCode >= 400)
            {
                var day = DateOnly.FromDateTime(start.DateTime);
                var after = (await ReadAppointmentsAsync(client.MindbodyClientId, day, day, (int)bookingId, CancellationToken.None)).FirstOrDefault();
                // A cancelled appointment drops out of the list, so absence means the cancellation landed.
                if (after != null && !IsCancelledAppointment(after)) throw;
            }

            if (appt.SessionTypeId is { } st)
                await _claims.ForgetAsync($"appt-booking:{userName}:{st}:{start.UtcDateTime:yyyyMMddTHHmm}");
            return Cancelled(bookingId, late);
        }, ct);
    }

    private static StudioResult Cancelled(long bookingId, bool late) =>
        new(200, StudioJson.Serialize(new { bookingId, cancelled = true, lateCancelled = late }));

    // =============================================================================================
    // 5. Trainers
    // =============================================================================================

    public async Task<object> ListTrainersAsync()
    {
        using var cts = Budget();
        var ct = cts.Token;
        var (staff, complete) = await Paging.AllAsync<Staff>(async (off, lim) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestLimit = lim,
                RequestOffset = off,
            }, cancellationToken: ct), false, ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);
        return new
        {
            complete,
            trainers = staff.Select(s => new
            {
                id = s.Id,
                firstName = s.FirstName,
                lastName = s.LastName,
                name = s.Name,
                displayName = s.DisplayName,
                email = s.Email,
                mobilePhone = s.MobilePhone,
                homePhone = s.HomePhone,
                workPhone = s.WorkPhone,
                address = s.Address,
                city = s.City,
                state = s.State,
                postalCode = s.PostalCode,
                country = s.Country,
                bio = s.Bio,
                imageUrl = s.ImageUrl,
                active = s.Active,
            }).ToList(),
        };
    }
}
