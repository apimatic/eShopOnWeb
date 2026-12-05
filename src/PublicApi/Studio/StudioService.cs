using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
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

/// <summary>The studio features. Every public method runs inside one request budget.</summary>
public class StudioService
{
    private const int MaxRangeDays = 366;
    private const int MaxClassRangeDays = 92;

    private readonly MindbodyGateway _gw;
    private readonly StudioClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, StudioClaimStore claims, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _gw = gw;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget

    public async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(MindbodySettings.RequestBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer within the time allowed.");
        }
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            var zone = await _gw.GetSiteZoneAsync(ct);
            var today = SiteTime.Today(zone);
            var f = from ?? today;
            var t = to ?? (from == null ? today.AddDays(7) : f.AddDays(7));
            if (t < f) throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (t.DayNumber - f.DayNumber > MaxClassRangeDays)
                throw StudioException.BadRequest($"The range must not be longer than {MaxClassRangeDays} days.");

            var all = await ReadClassesAsync(zone, f, t, null, schedulingWindow: true, ct);
            var now = DateTimeOffset.UtcNow;
            var items = new List<StudioClassDto>();
            foreach (var c in all.Items)
            {
                var view = ToView(c, zone);
                if (view == null || !IsOffered(c, view, now)) continue;
                var d = DateOnly.FromDateTime(view.Value.Start.DateTime);
                if (d < f || d > t) continue;
                items.Add(ToDto(c, view.Value));
            }
            return new ClassListResponse(items.OrderBy(i => i.StartTime).ToList(), all.IsComplete, all.TotalResults);
        });

    private Task<PagedResult<Class>> ReadClassesAsync(TimeZoneInfo zone, DateOnly from, DateOnly to, int? classId, bool schedulingWindow, CancellationToken ct) =>
        _gw.ReadAllAsync("GetClasses",
            (token, limit, offset) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = SiteTime.DateParam(from, zone),
                RequestEndDateTime = SiteTime.DateParam(to, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow,
                RequestClassIds = classId == null ? null : new[] { classId.Value },
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct),
            r => r.Classes, r => r.PaginationResponse, ct);

    private static (DateTimeOffset Start, DateTimeOffset End)? ToView(Class c, TimeZoneInfo zone)
    {
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) return null;
        // Class times are the studio's wall clock (no offset on the wire): attach the site's offset.
        return (SiteTime.FromSiteLocal(c.StartDateTime.Value, zone), SiteTime.FromSiteLocal(c.EndDateTime.Value, zone));
    }

    private static bool IsOffered(Class c, (DateTimeOffset Start, DateTimeOffset End)? view, DateTimeOffset now) =>
        c.IsCanceled != true && c.Active != false && c.IsAvailable != false && view!.Value.Start > now;

    private static StudioClassDto ToDto(Class c, (DateTimeOffset Start, DateTimeOffset End) v) =>
        new(c.Id!.Value, c.ClassDescription?.Name, c.Location?.Id, c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name, v.Start, v.End,
            c.MaxCapacity == null ? null : Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)));

    // ------------------------------------------------------------------ 2. session times

    public Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber > MaxRangeDays)
                throw StudioException.BadRequest($"The range must not be longer than {MaxRangeDays} days.");

            var zone = await _gw.GetSiteZoneAsync(ct);
            var type = await GetOfferedSessionTypeAsync(sessionTypeId, ct);
            var minutes = type.DefaultTimeLength;
            if (minutes is null or <= 0)
                throw new StudioException(HttpStatusCode.UnprocessableEntity, "This session type has no length set, so its times cannot be listed.");

            // The studio's grid of start times: the same whether or not any trainer is free.
            var grid = await _gw.ReadAllAsync("GetActiveSessionTimes",
                (token, limit, offset) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = new[] { sessionTypeId },
                    RequestLimit = limit,
                    RequestOffset = offset
                }, cancellationToken: ct),
                r => r.ActiveSessionTimes, r => r.PaginationResponse, ct);

            var times = grid.Items.Select(ParseTimeOfDay).Distinct().OrderBy(t => t).ToList();
            var items = new List<SlotDto>();
            for (var d = from; d <= to; d = d.AddDays(1))
                foreach (var t in times)
                {
                    var startLocal = d.ToDateTime(t);
                    items.Add(new SlotDto(SiteTime.FromSiteLocal(startLocal, zone),
                        SiteTime.FromSiteLocal(startLocal.AddMinutes(minutes!.Value), zone)));
                }
            return new SlotListResponse(sessionTypeId, items, grid.IsComplete);
        });

    private static TimeOnly ParseTimeOfDay(string s)
    {
        if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return TimeOnly.FromDateTime(dt);
        throw new StudioException(HttpStatusCode.BadGateway, "The studio returned a session time that could not be read.");
    }

    private async Task<SessionType> GetOfferedSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _gw.ReadAllAsync("GetSessionTypes",
            (token, limit, offset) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct),
            r => r.SessionTypes, r => r.PaginationResponse, ct);

        var found = types.Items.FirstOrDefault(s => s.Id == sessionTypeId && s.Type == Type1.Appointment);
        if (found != null) return found;
        if (!types.IsComplete)
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's session types could not be fully read; please retry.");
        throw StudioException.NotFound("That is not a one-to-one session type the studio offers.");
    }

    // ------------------------------------------------------------------ 3. book

    public Task<(BookingResponse Booking, bool Created)> BookClassAsync(string? username, BookClassRequest request, CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            var user = RequireUser(username);
            // A retried request must answer with the first result, even though the class may be full now.
            var done = await _claims.FindAsync($"class|{StudioClaimStore.Norm(user)}|{request.ClassId}", ct);
            if (done is { State: StudioClaim.Done, ExternalId: not null })
                return (new BookingResponse(long.Parse(done.ExternalId, CultureInfo.InvariantCulture), "class", done.StartTime, done.EndTime, request.ClassId), false);

            var zone = await _gw.GetSiteZoneAsync(ct);
            var cls = await FindClassAsync(request.ClassId, zone, forShopper: true, ct);
            var clientId = await EnsureClientAsync(user, request, ct);
            return await BookClassForClientAsync(user, clientId, cls, zone, ct);
        });

    public Task<(BookingResponse Booking, bool Created)> BookClassForShopperAsync(string? shopper, int classId, CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("'shopper' is required.");
            var zone = await _gw.GetSiteZoneAsync(ct);
            // Any class in the timetable, but the shopper must already be a studio client.
            var cls = await FindClassAsync(classId, zone, forShopper: false, ct);
            var clientClaim = await _claims.FindAsync(ClientKey(shopper), ct);
            if (clientClaim is not { State: StudioClaim.Done, ExternalId: not null })
                throw StudioException.NotFound("That shopper is not a studio client yet; they must book once themselves first.");
            var confirmed = await _gw.ReadAsync("GetClients", t => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestClientIDs = new[] { clientClaim.ExternalId }
            }, cancellationToken: ct), ct);
            if (confirmed.Clients == null || confirmed.Clients.All(c => c.Id != clientClaim.ExternalId))
                throw StudioException.NotFound("That shopper's studio client could not be found.");
            return await BookClassForClientAsync(shopper, clientClaim.ExternalId, cls, zone, ct);
        });

    private record ClassView(Class Class, DateTimeOffset Start, DateTimeOffset End);

    private async Task<ClassView> FindClassAsync(int classId, TimeZoneInfo zone, bool forShopper, CancellationToken ct)
    {
        var today = SiteTime.Today(zone);
        var read = await ReadClassesAsync(zone, today, today.AddDays(MaxRangeDays), classId, schedulingWindow: forShopper, ct);
        var c = read.Items.FirstOrDefault(x => x.Id == classId);
        if (c == null)
        {
            if (!read.IsComplete)
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The timetable could not be fully read; please retry.");
            throw StudioException.NotFound("That class is not in the studio's timetable.");
        }
        var view = ToView(c, zone) ?? throw new StudioException(HttpStatusCode.BadGateway, "The studio returned a class without times.");
        if (c.IsCanceled == true || c.Active == false)
            throw StudioException.NotFound("That class is not available.");
        if (forShopper)
        {
            if (!IsOffered(c, view, DateTimeOffset.UtcNow))
            {
                if (c.MaxCapacity != null && (c.TotalBooked ?? 0) >= c.MaxCapacity)
                    throw StudioException.Conflict("That class is full.");
                throw StudioException.NotFound("That class is not open for booking.");
            }
            if (c.MaxCapacity != null && (c.TotalBooked ?? 0) >= c.MaxCapacity)
                throw StudioException.Conflict("That class is full.");
        }
        return new ClassView(c, view.Start, view.End);
    }

    private async Task<(BookingResponse, bool)> BookClassForClientAsync(
        string user, string clientId, ClassView cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Class.Id!.Value;
        var key = $"class|{StudioClaimStore.Norm(user)}|{classId}";

        var (outcome, created) = await ClaimedWriteAsync(key, "class", user, classId,
            reconcile: async () =>
            {
                using var rc = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var visits = await ReadVisitsAsync(zone, clientId, DateOnly.FromDateTime(cls.Start.DateTime), DateOnly.FromDateTime(cls.Start.DateTime), rc.Token);
                var v = visits.Items.FirstOrDefault(x => x.ClassId == classId && IsActiveVisit(x));
                return v?.Id == null ? null : new ClaimOutcome(v.Id.Value.ToString(CultureInfo.InvariantCulture), cls.Start, cls.End);
            },
            write: async () =>
            {
                var r = await _gw.WriteAsync("AddClientToClass", t => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false }
                }, cancellationToken: ct), ct);
                return r.Visit?.Id == null ? null : new ClaimOutcome(r.Visit.Id.Value.ToString(CultureInfo.InvariantCulture), cls.Start, cls.End);
            }, ct);

        return (new BookingResponse(long.Parse(outcome.ExternalId, CultureInfo.InvariantCulture), "class", outcome.Start ?? cls.Start, outcome.End ?? cls.End, classId), created);
    }

    private static bool IsActiveVisit(Visit v) => v.LateCancelled != true && v.Action != Action1.Removed;

    private async Task<PagedResult<Visit>> ReadVisitsAsync(TimeZoneInfo zone, string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        return await _gw.ReadAllAsync("GetClientVisits",
            (token, limit, offset) => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteTime.DateParam(from, zone),
                RequestEndDate = SiteTime.DateParam(to, zone),
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct),
            r => r.Visits, r => r.PaginationResponse, ct);
    }

    public Task<(BookingResponse Booking, bool Created)> BookAppointmentAsync(string? username, BookAppointmentRequest request, CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            var user = RequireUser(username);
            var zone = await _gw.GetSiteZoneAsync(ct);

            var startLocal = SiteTime.ToSiteLocal(request.StartTime, zone);
            startLocal = new DateTime(startLocal.Year, startLocal.Month, startLocal.Day, startLocal.Hour, startLocal.Minute, 0);
            var start = SiteTime.FromSiteLocal(startLocal, zone);
            var key = $"appt|{StudioClaimStore.Norm(user)}|{request.SessionTypeId}|{request.StaffId}|{request.LocationId}|{start.UtcDateTime:yyyyMMddHHmm}";

            // A retried request must answer with the first result, even though the time is taken now.
            var earlier = await _claims.FindAsync(key, ct);
            if (earlier is { State: StudioClaim.Done, ExternalId: not null })
                return (new BookingResponse(long.Parse(earlier.ExternalId, CultureInfo.InvariantCulture), "appointment", earlier.StartTime, earlier.EndTime, null), false);

            var type = await GetOfferedSessionTypeAsync(request.SessionTypeId, ct);
            var minutes = type.DefaultTimeLength;
            if (minutes is null or <= 0)
                throw new StudioException(HttpStatusCode.UnprocessableEntity, "This session type has no length set, so it cannot be booked.");

            if (start <= DateTimeOffset.UtcNow) throw StudioException.BadRequest("That time has already passed.");
            var end = SiteTime.FromSiteLocal(startLocal.AddMinutes(minutes!.Value), zone);

            // The time must be one the studio can actually take: a trainer free for it at that location.
            var day = DateOnly.FromDateTime(startLocal);
            var bookable = await _gw.ReadAllAsync("GetBookableItems",
                (token, limit, offset) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = new[] { request.SessionTypeId },
                    RequestLocationIds = new[] { request.LocationId },
                    RequestStaffIds = new[] { request.StaffId },
                    RequestStartDate = SiteTime.DateParam(day, zone),
                    RequestEndDate = SiteTime.DateParam(day, zone),
                    RequestLimit = limit,
                    RequestOffset = offset
                }, cancellationToken: ct),
                r => r.Availabilities, r => r.PaginationResponse, ct);

            var match = bookable.Items.Any(a =>
                a.Staff?.Id == request.StaffId && a.Location?.Id == request.LocationId &&
                a.StartDateTime != null && a.StartDateTime.Value.DateTime <= startLocal &&
                startLocal <= (a.BookableEndDateTime ?? a.EndDateTime?.AddMinutes(-minutes.Value) ?? a.StartDateTime.Value).DateTime);
            if (!match)
            {
                if (!bookable.IsComplete)
                    throw new StudioException(HttpStatusCode.ServiceUnavailable, "Availability could not be fully read; please retry.");
                throw StudioException.Conflict("That trainer is not available at that time and place.");
            }

            var clientId = await EnsureClientAsync(user, request, ct);

            var (outcome, created) = await ClaimedWriteAsync(key, "appointment", user, null,
                reconcile: async () =>
                {
                    using var rc = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var appts = await _gw.ReadAllAsync("GetStaffAppointments",
                        (token, limit, offset) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                        {
                            SiteId = _gw.SiteId,
                            Authorization = token,
                            RequestClientId = clientId,
                            RequestStartDate = SiteTime.DateParam(day, zone),
                            RequestEndDate = SiteTime.DateParam(day, zone),
                            RequestLimit = limit,
                            RequestOffset = offset
                        }, cancellationToken: rc.Token),
                        r => r.Appointments, r => r.PaginationResponse, rc.Token);
                    var a = appts.Items.FirstOrDefault(x =>
                        x.StaffId == request.StaffId && x.SessionTypeId == request.SessionTypeId &&
                        x.LocationId == request.LocationId && x.StartDateTime != null &&
                        x.StartDateTime.Value.DateTime == startLocal &&
                        x.Status != Status.Cancelled && x.Status != Status.LateCancelled);
                    return a?.Id == null ? null : new ClaimOutcome(a.Id.Value.ToString(CultureInfo.InvariantCulture), start, end);
                },
                write: async () =>
                {
                    var r = await _gw.WriteAsync("AddAppointment", t => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = t,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = request.LocationId,
                            SessionTypeId = request.SessionTypeId,
                            StaffId = request.StaffId,
                            // Mindbody takes the studio's wall clock here.
                            StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified), TimeSpan.Zero),
                            SendEmail = false
                        }
                    }, cancellationToken: ct), ct);
                    return r.Appointment?.Id == null ? null : new ClaimOutcome(r.Appointment.Id.Value.ToString(CultureInfo.InvariantCulture), start, end);
                }, ct);

            return (new BookingResponse(long.Parse(outcome.ExternalId, CultureInfo.InvariantCulture), "appointment", outcome.Start ?? start, outcome.End ?? end, null), created);
        });

    // ------------------------------------------------------------------ 4. cancel

    public Task<CancelResponse> CancelClassBookingAsync(string? username, long bookingId, CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            var user = RequireUser(username);
            var id = bookingId.ToString(CultureInfo.InvariantCulture);
            var cancelKey = $"cancel|class|{id}";
            var done = await AlreadyCancelledAsync(cancelKey, user, ct);
            if (done) return new CancelResponse(bookingId, "cancelled");

            var clientId = await RequireClientIdAsync(user, ct);
            var zone = await _gw.GetSiteZoneAsync(ct);
            var today = SiteTime.Today(zone);

            // Prove the visit is the caller's own: our own record of it, else the studio's visits for their client.
            var mine = await _claims.FindByExternalIdAsync("class", user, id, ct);
            var classId = mine?.ClassId ?? (await _claims.FindAsync(cancelKey, ct))?.ClassId;
            if (classId == null)
            {
                var visits = await ReadVisitsAsync(zone, clientId, today.AddDays(-1), today.AddDays(MaxRangeDays), ct);
                var v = visits.Items.FirstOrDefault(x => x.Id == bookingId && IsActiveVisit(x));
                if (v?.ClassId == null)
                {
                    if (!visits.IsComplete)
                        throw new StudioException(HttpStatusCode.ServiceUnavailable, "Your bookings could not be fully read; please retry.");
                    throw StudioException.NotFound("You have no such class booking.");
                }
                classId = v.ClassId;
            }

            await ClaimedWriteAsync(cancelKey, "cancel-class", user, classId,
                reconcile: async () =>
                {
                    using var rc = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var visits = await ReadVisitsAsync(zone, clientId, today.AddDays(-1), today.AddDays(MaxRangeDays), rc.Token);
                    return visits.IsComplete && visits.Items.All(x => x.Id != bookingId || !IsActiveVisit(x)) ? new ClaimOutcome(id) : null;
                },
                write: async () =>
                {
                    await _gw.WriteAsync("RemoveClientFromClass", t => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = t,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = classId.Value,
                            ClientId = clientId,
                            VisitId = checked((int)bookingId),
                            SendEmail = false
                        }
                    }, cancellationToken: ct), ct);
                    return new ClaimOutcome(id);
                }, ct);

            await ReleaseBookingClaimAsync("class", user, id, ct);
            return new CancelResponse(bookingId, "cancelled");
        });

    public Task<CancelResponse> CancelAppointmentBookingAsync(string? username, long bookingId, CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            var user = RequireUser(username);
            var id = bookingId.ToString(CultureInfo.InvariantCulture);
            var cancelKey = $"cancel|appointment|{id}";
            if (await AlreadyCancelledAsync(cancelKey, user, ct)) return new CancelResponse(bookingId, "cancelled");

            var clientId = await RequireClientIdAsync(user, ct);
            var zone = await _gw.GetSiteZoneAsync(ct);
            var today = SiteTime.Today(zone);

            async Task<PagedResult<Appointment>> Load(CancellationToken c) =>
                await _gw.ReadAllAsync("GetStaffAppointments",
                    (token, limit, offset) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        RequestClientId = clientId,
                        RequestAppointmentIds = new[] { checked((int)bookingId) },
                        RequestStartDate = SiteTime.DateParam(today.AddDays(-1), zone),
                        RequestEndDate = SiteTime.DateParam(today.AddDays(MaxRangeDays), zone),
                        RequestLimit = limit,
                        RequestOffset = offset
                    }, cancellationToken: c),
                    r => r.Appointments, r => r.PaginationResponse, c);

            var priorCancel = await _claims.FindAsync(cancelKey, ct);   // an earlier attempt of this caller proved ownership
            var found = priorCancel == null ? await Load(ct) : new PagedResult<Appointment>(new List<Appointment>(), true, 0);
            var appt = found.Items.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
            if (appt == null && priorCancel == null)
            {
                if (!found.IsComplete)
                    throw new StudioException(HttpStatusCode.ServiceUnavailable, "Your bookings could not be fully read; please retry.");
                throw StudioException.NotFound("You have no such appointment booking.");
            }
            if (appt != null && (appt.Status == Status.Cancelled || appt.Status == Status.LateCancelled))
                return new CancelResponse(bookingId, "cancelled");

            await ClaimedWriteAsync(cancelKey, "cancel-appointment", user, null,
                reconcile: async () =>
                {
                    using var rc = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var again = await Load(rc.Token);
                    // Mindbody stops listing a cancelled appointment, so absent from a complete list means cancelled.
                    var a = again.Items.FirstOrDefault(x => x.Id == bookingId);
                    var gone = a == null ? again.IsComplete : a.Status == Status.Cancelled || a.Status == Status.LateCancelled;
                    return gone ? new ClaimOutcome(id) : null;
                },
                write: async () =>
                {
                    await _gw.WriteAsync("UpdateAppointment", t => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = t,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false }
                    }, cancellationToken: ct), ct);
                    return new ClaimOutcome(id);
                }, ct);

            await ReleaseBookingClaimAsync("appointment", user, id, ct);
            return new CancelResponse(bookingId, "cancelled");
        });

    private async Task<bool> AlreadyCancelledAsync(string cancelKey, string user, CancellationToken ct)
    {
        var existing = await _claims.FindAsync(cancelKey, ct);
        if (existing == null) return false;
        if (existing.Username != StudioClaimStore.Norm(user)) throw StudioException.NotFound("You have no such booking.");
        return existing.State == StudioClaim.Done;
    }

    private async Task ReleaseBookingClaimAsync(string kind, string user, string bookingId, CancellationToken ct)
    {
        var claim = await _claims.FindByExternalIdAsync(kind, user, bookingId, ct);
        if (claim != null) await _claims.ReleaseAsync(claim.Key, ct);
    }

    private async Task<string> RequireClientIdAsync(string user, CancellationToken ct)
    {
        var c = await _claims.FindAsync(ClientKey(user), ct);
        if (c is { State: StudioClaim.Done, ExternalId: not null }) return c.ExternalId;
        throw StudioException.NotFound("You have no studio bookings.");
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<TrainerListResponse> ListTrainersAsync(CancellationToken abort) =>
        RunAsync(abort, async ct =>
        {
            var staff = await _gw.ReadAllAsync("GetStaff",
                (token, limit, offset) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset
                }, cancellationToken: ct),
                r => r.StaffMembers, r => r.PaginationResponse, ct);

            var trainers = staff.Items.Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true).ToList();
            // Without staff-viewing permission Mindbody hides every contact field: that is a token problem, not data.
            if (trainers.Count > 0 && trainers.All(s => string.IsNullOrEmpty(s.Email) && string.IsNullOrEmpty(s.MobilePhone) &&
                    string.IsNullOrEmpty(s.HomePhone) && string.IsNullOrEmpty(s.WorkPhone) && string.IsNullOrEmpty(s.Address)))
                _logger.LogWarning("No trainer carries any contact detail; the studio login may lack permission to view staff details.");

            return new TrainerListResponse(trainers.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.Bio, s.ClassTeacher, s.AppointmentInstructor)).ToList(), staff.IsComplete, staff.TotalResults);
        });

    // ------------------------------------------------------------------ clients

    private static string ClientKey(string user) => $"client|{StudioClaimStore.Norm(user)}";

    private static string RequireUser(string? username) =>
        string.IsNullOrWhiteSpace(username) ? throw new StudioException(HttpStatusCode.Unauthorized, "The token carries no user.") : username;

    private async Task<string> EnsureClientAsync(string user, NewClientDetails d, CancellationToken ct)
    {
        var key = ClientKey(user);
        var existing = await _claims.FindAsync(key, ct);
        if (existing is { State: StudioClaim.Done, ExternalId: not null }) return existing.ExternalId;

        // First booking: everything the studio asks of a new client must be here, and valid, before we claim.
        var missing = new List<string>();
        if (d.HomeLocationId == null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate == null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("A first booking needs the new-client details: " + string.Join(", ", missing) + ".");
        if (d.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow) || d.BirthDate.Value.Year < 1900)
            throw StudioException.BadRequest("birthDate is not a valid date of birth.");

        var locations = await _gw.ReadAllAsync("GetLocations",
            (token, limit, offset) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct),
            r => r.Locations, r => r.PaginationResponse, ct);
        if (locations.Items.All(l => l.Id != d.HomeLocationId))
        {
            if (!locations.IsComplete)
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's locations could not be fully read; please retry.");
            throw StudioException.BadRequest("homeLocationId is not one of the studio's locations.");
        }

        var referrals = await _gw.ReadAsync("GetClientReferralTypes", t => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = t }, cancellationToken: ct), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email ?? (user.Contains('@') ? user : null);
        if (identity == null) throw new StudioException(HttpStatusCode.Unauthorized, "Unknown user.");
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? (email ?? user).Split('@')[0] : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "eShopOnWeb" : d.LastName.Trim();

        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "FirstName", "LastName", "HomeLocation"
        };
        if (!string.IsNullOrEmpty(email)) supplied.Add("Email");
        var required = await _gw.ReadAsync("GetRequiredClientFields", t => _gw.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = t }, cancellationToken: ct), ct);
        var unmet = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(HttpStatusCode.UnprocessableEntity, "The studio also requires: " + string.Join(", ", unmet) + ".");

        async Task<ClaimOutcome?> FindExisting(CancellationToken c)
        {
            if (string.IsNullOrEmpty(email)) return null;
            var dup = await _gw.ReadAllAsync("GetClientDuplicates",
                (token, limit, offset) => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestFirstName = first,
                    RequestLastName = last,
                    RequestEmail = email,
                    RequestLimit = limit,
                    RequestOffset = offset
                }, cancellationToken: c),
                r => r.ClientDuplicates, r => r.PaginationResponse, c);
            var hit = dup.Items.FirstOrDefault(x => x.Id != null && string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase));
            return hit == null ? null : new ClaimOutcome(hit.Id!);
        }

        var (outcome, _) = await ClaimedWriteAsync(key, "client", user, null,
            reconcile: async () =>
            {
                using var rc = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                return await FindExisting(rc.Token);
            },
            write: async () =>
            {
                var r = await _gw.WriteAsync("AddClient", t => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddClientRequest
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        AddressLine1 = d.AddressLine1!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        BirthDate = new DateTimeOffset(d.BirthDate.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = referral,
                        HomeLocation = new Location { Id = d.HomeLocationId },
                        SendAccountEmails = false,
                        SendScheduleEmails = false,
                        SendPromotionalEmails = false
                    }
                }, cancellationToken: ct), ct);
                return string.IsNullOrWhiteSpace(r.Client?.Id) ? null : new ClaimOutcome(r.Client.Id);
            }, ct);
        return outcome.ExternalId;
    }

    // ------------------------------------------------------------------ claim -> SDK call -> record

    /// <summary>
    /// Every write follows one order: claim, SDK call, record the result.
    /// The claim is the app's own row, refused by the store to a second caller, so a retried request
    /// (or two at once) never reaches Mindbody twice and a repeat answers with the first result.
    /// </summary>
    private async Task<(ClaimOutcome Outcome, bool Created)> ClaimedWriteAsync(
        string key, string kind, string user, int? classId,
        Func<Task<ClaimOutcome?>> reconcile, Func<Task<ClaimOutcome?>> write, CancellationToken ct)
    {
        StudioClaim? held = null;
        for (var attempt = 0; attempt < 3 && held == null; attempt++)
        {
            var (claim, owned) = await _claims.TryClaimAsync(key, kind, user, classId, ct);
            if (owned) { held = claim; break; }

            if (claim.State == StudioClaim.Done)
                return (FromClaim(claim), false);

            var settled = await _claims.WaitForSettleAsync(key, ct);
            if (settled == null) continue;                       // released meanwhile: claim again
            if (settled.State == StudioClaim.Done)
                return (FromClaim(settled), false);

            // The earlier attempt ended without a known result. Look at Mindbody before doing anything.
            var found = await ReconcileAsync(reconcile);
            if (found != null)
            {
                await _claims.CompleteAsync(key, found, ct);
                return (found, false);
            }
            await _claims.ReleaseAsync(key, ct);                 // it never happened: take the claim over
        }
        if (held == null)
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The same request is still being processed; please retry shortly.");

        // The studio may already hold this write (our database could have been restored, or an earlier
        // attempt landed unseen): adopt it instead of writing a second one.
        var already = await ReconcileAsync(reconcile);
        if (already != null)
        {
            await _claims.CompleteAsync(key, already, CancellationToken.None);
            return (already, false);
        }

        ClaimOutcome? outcome;
        try
        {
            outcome = await write();
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var found = await ReconcileAsync(reconcile);
            if (found == null)
            {
                await _claims.MarkUnknownAsync(key, CancellationToken.None);
                throw new StudioUnknownOutcomeException(ex.Message, ex);
            }
            await _claims.CompleteAsync(key, found, CancellationToken.None);
            return (found, true);
        }
        catch (StudioException)
        {
            // Mindbody refused. It may still hold the result of an earlier identical request (e.g. "already booked").
            var found = await ReconcileAsync(reconcile);
            if (found != null)
            {
                await _claims.CompleteAsync(key, found, CancellationToken.None);
                return (found, false);
            }
            await _claims.ReleaseAsync(key, CancellationToken.None);
            throw;
        }
        catch (OperationCanceledException)
        {
            await _claims.MarkUnknownAsync(key, CancellationToken.None);   // our budget ran out mid-write
            throw;
        }

        if (outcome == null)
        {
            var found = await ReconcileAsync(reconcile);
            if (found == null)
            {
                await _claims.MarkUnknownAsync(key, CancellationToken.None);
                throw new StudioException(HttpStatusCode.BadGateway, "The studio did not confirm the request; please retry.");
            }
            outcome = found;
        }
        await _claims.CompleteAsync(key, outcome, CancellationToken.None);
        return (outcome, true);
    }

    private async Task<ClaimOutcome?> ReconcileAsync(Func<Task<ClaimOutcome?>> reconcile)
    {
        try { return await reconcile(); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not settle a studio write by re-reading");
            return null;
        }
    }

    private static ClaimOutcome FromClaim(StudioClaim c) => new(c.ExternalId ?? string.Empty, c.StartTime, c.EndTime);
}
