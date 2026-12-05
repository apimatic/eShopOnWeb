using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private const int TimetableDays = 180;
    private const int CancelWindowDays = 365;
    private static readonly TimeSpan BookingClaimTtl = TimeSpan.FromMinutes(5);

    // ---------------------------------------------------------------- reads shared by the writes

    private async Task<Class?> FindClass(int classId, TimeZoneInfo zone, CancellationToken t)
    {
        var today = _clock.Now(zone).DateTime.Date;
        var r = await Call(token => _client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = DayStart(today.AddDays(-1), zone),
            RequestEndDateTime = DayEnd(today.AddDays(TimetableDays), zone),
            RequestSchedulingWindow = true
        }, cancellationToken: t), t);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    private async Task<Visit?> FindVisit(string clientId, DateTime fromDay, DateTime toDay, Func<Visit, bool> match, TimeZoneInfo zone, CancellationToken t)
    {
        var (visits, complete, _) = await Walk<Visit>(async (limit, offset) =>
        {
            var r = await Call(token => _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DayStart(fromDay, zone),
                RequestEndDate = DayEnd(toDay, zone),
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: t), t);
            return (r.Visits, r.PaginationResponse);
        });
        var found = visits.FirstOrDefault(match);
        if (found is null && !complete) throw new StudioException(503, "The bookings could not be fully read; try again.");
        return found;
    }

    private async Task<Appointment?> FindAppointment(string clientId, DateTime fromDay, DateTime toDay, Func<Appointment, bool> match,
        IReadOnlyList<int>? ids, TimeZoneInfo zone, CancellationToken t)
    {
        var (items, complete, _) = await Walk<Appointment>(async (limit, offset) =>
        {
            var r = await Call(token => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = DayStart(fromDay, zone),
                RequestEndDate = DayEnd(toDay, zone),
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: t), t);
            return (r.Appointments, r.PaginationResponse);
        });
        var found = items.FirstOrDefault(match);
        if (found is null && !complete) throw new StudioException(503, "The bookings could not be fully read; try again.");
        return found;
    }

    private static bool IsCancelled(Appointment a) => a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled"));

    // ---------------------------------------------------------------- feature 3: book a class

    public Task<StudioBookingResponse> BookClass(string identity, ClassBookingRequest request, CancellationToken ct) => Run(ct, async t =>
    {
        var zone = await _clock.GetZoneAsync(t);
        var key = ClientKey(identity);
        var cls = await FindClass(request.ClassId, zone, t)
                  ?? throw StudioException.NotFound($"Class {request.ClassId} was not found.");
        var existing = await FindLedgerClient(key, t);
        return await BookClassCore(key, existing, cls, zone, shopperMode: true, () => EnsureClient(identity, request, t), t);
    });

    public Task<StudioBookingResponse> AdminBookClass(string? shopper, int classId, CancellationToken ct) => Run(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("'shopper' is required.");
        var zone = await _clock.GetZoneAsync(t);
        var user = await _users.FindByNameAsync(shopper);
        if (user is null) throw StudioException.NotFound($"Shopper '{shopper}' does not exist.");
        var key = ClientKey(user.UserName ?? shopper);
        var existing = await FindLedgerClient(key, t)
                       ?? throw StudioException.NotFound($"Shopper '{shopper}' is not a studio client yet; they must make their first booking themselves.");
        var cls = await FindClass(classId, zone, t) ?? throw StudioException.NotFound($"Class {classId} is not in the timetable.");
        return await BookClassCore(key, existing, cls, zone, shopperMode: false, () => Task.FromResult(existing), t);
    });

    private async Task<StudioBookingResponse> BookClassCore(string key, string? existingClient, Class cls, TimeZoneInfo zone, bool shopperMode,
        Func<Task<string>> ensureClient, CancellationToken t)
    {
        var classId = cls.Id!.Value;
        var start = StudioClock.FromWall(cls.StartDateTime!.Value, zone);
        var end = cls.EndDateTime is { } e ? StudioClock.FromWall(e, zone) : (DateTimeOffset?)null;
        var day = start.DateTime.Date;
        StudioBookingResponse Done(long id) => new(id, "class", StudioClock.Iso(start), end is null ? null : StudioClock.Iso(end.Value));

        // a booking that already exists is the answer, whatever state the class is in now
        if (existingClient is not null &&
            await FindVisit(existingClient, day, day, v => v.ClassId == classId && v.LateCancelled != true, zone, t) is { Id: { } known })
            return Done(known);

        var now = _clock.Now(zone);
        if (cls.IsCanceled == true || cls.Active != true) throw StudioException.Conflict("The class is canceled.");
        if (StudioClock.FromWall(cls.EndDateTime ?? cls.StartDateTime.Value, zone) <= now) throw StudioException.Conflict("The class is over.");
        if (shopperMode && !Attendable(cls, zone, now) && !(cls.IsAvailable == false && cls.MaxCapacity is { } mc && cls.TotalBooked >= mc))
            throw StudioException.Conflict("The class is not open for booking.");
        if (cls.MaxCapacity is { } cap && cls.TotalBooked >= cap) throw StudioException.Conflict("The class is full.");

        var clientId = existingClient ?? await ensureClient();
        var opKey = $"class:{key}:{classId}";
        var id = await ClaimedWrite(opKey, key, async ct =>
        {
            if (await FindVisit(clientId, day, day, v => v.ClassId == classId && v.LateCancelled != true, zone, ct) is { Id: { } already })
                return already.ToString();

            var response = await Write(token => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, Waitlist = false }
            }, cancellationToken: ct),
            async s => await FindVisit(clientId, day, day, v => v.ClassId == classId && v.LateCancelled != true, zone, s) is { } v
                ? new AddClientToClassResponse { Visit = new AddClientToClassVisit { Id = v.Id } }
                : null, ct);

            var visitId = response.Visit?.Id
                          ?? (await FindVisit(clientId, day, day, v => v.ClassId == classId && v.LateCancelled != true, zone, ct))?.Id
                          ?? throw new StudioException(502, "The studio did not confirm the booking.");
            return visitId.ToString();
        }, t, BookingClaimTtl);
        return Done(long.Parse(id));
    }

    // ---------------------------------------------------------------- feature 3: book a one-to-one session

    public Task<StudioBookingResponse> BookAppointment(string identity, AppointmentBookingRequest request, CancellationToken ct) => Run(ct, async t =>
    {
        var zone = await _clock.GetZoneAsync(t);
        var key = ClientKey(identity);
        var type = await FindSessionType(request.SessionTypeId, t);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);

        var start = TimeZoneInfo.ConvertTime(request.StartTime, zone);
        var wall = start.DateTime;
        if (start <= _clock.Now(zone)) throw StudioException.BadRequest("The session must start in the future.");
        var day = wall.Date;

        var existing = await FindLedgerClient(key, t);
        bool Same(Appointment a) => a.SessionTypeId == request.SessionTypeId && !IsCancelled(a)
                                    && a.StartDateTime is { } s && s.DateTime == wall;
        if (existing is not null && await FindAppointment(existing, day, day, Same, null, zone, t) is { Id: { } known })
            return new StudioBookingResponse(known, "appointment", StudioClock.Iso(start), StudioClock.Iso(start + length));

        // the start must be one of the session times, and a trainer must be free then
        var times = await ActiveTimes(request.SessionTypeId, t);
        if (times.Count > 0 && !times.Contains(wall.TimeOfDay))
            throw StudioException.BadRequest("That is not a time a session of this type can start.");

        var (items, complete, _) = await Walk<Availability>(async (limit, offset) =>
        {
            var r = await Call(token => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestStartDate = DayStart(day, zone),
                RequestEndDate = DayEnd(day, zone),
                RequestLocationIds = request.LocationId is { } l ? [l] : null,
                RequestStaffIds = request.StaffId is { } sid ? [sid] : null,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: t), t);
            return (r.Availabilities, r.PaginationResponse);
        });
        var slot = items.FirstOrDefault(a => a.StartDateTime is { } s && a.EndDateTime is { } e
            && s.DateTime <= wall && wall <= (a.BookableEndDateTime ?? e).DateTime
            && a.Staff?.Id is not null && a.Location?.Id is not null);
        if (slot is null)
        {
            if (!complete) throw new StudioException(503, "The availability could not be fully read; try again.");
            throw StudioException.Conflict("No trainer is free at that time.");
        }

        var clientId = existing ?? await EnsureClient(identity, request, t);
        var staffId = slot.Staff!.Id!.Value;
        var locationId = slot.Location!.Id!.Value;
        var opKey = $"appt:{key}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";
        var id = await ClaimedWrite(opKey, key, async ct =>
        {
            if (await FindAppointment(clientId, day, day, Same, null, zone, ct) is { Id: { } already }) return already.ToString();

            var response = await Write(token => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = staffId,
                    StartDateTime = start
                }
            }, cancellationToken: ct),
            async s => await FindAppointment(clientId, day, day, Same, null, zone, s) is { } a
                ? new AddAppointmentResponse { Appointment = a }
                : null, ct);

            var apptId = response.Appointment?.Id
                         ?? (await FindAppointment(clientId, day, day, Same, null, zone, ct))?.Id
                         ?? throw new StudioException(502, "The studio did not confirm the booking.");
            return apptId.ToString();
        }, t, BookingClaimTtl);
        return new StudioBookingResponse(long.Parse(id), "appointment", StudioClock.Iso(start), StudioClock.Iso(start + length));
    });

    // ---------------------------------------------------------------- feature 4: cancel

    public Task CancelClassBooking(string identity, long bookingId, CancellationToken ct) => Run<object?>(ct, async t =>
    {
        var key = ClientKey(identity);
        var opKey = $"cancel:class:{bookingId}";
        if (await AlreadyCancelled(opKey, key, t)) return null;
        var zone = await _clock.GetZoneAsync(t);
        var clientId = await FindLedgerClient(key, t) ?? throw StudioException.NotFound($"Booking {bookingId} was not found.");

        var today = _clock.Now(zone).DateTime.Date;
        var visit = await FindVisit(clientId, today.AddDays(-1), today.AddDays(CancelWindowDays), v => v.Id == bookingId && v.ClassId is not null, zone, t)
                    ?? throw StudioException.NotFound($"Booking {bookingId} was not found.");
        if (visit.LateCancelled == true) return null;
        var classId = visit.ClassId!.Value;

        await ClaimedWrite(opKey, key, async ct =>
        {
            await Write(token => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId }
            }, cancellationToken: ct),
            async s => await FindVisit(clientId, today.AddDays(-1), today.AddDays(CancelWindowDays), v => v.Id == bookingId && v.LateCancelled != true, zone, s) is null
                ? new RemoveClientFromClassResponse()
                : null, ct);
            return bookingId.ToString();
        }, t);
        await ForgetClaim($"class:{key}:{classId}", CancellationToken.None);
        return null;
    });

    public Task CancelAppointmentBooking(string identity, long bookingId, CancellationToken ct) => Run<object?>(ct, async t =>
    {
        var key = ClientKey(identity);
        var opKey = $"cancel:appt:{bookingId}";
        if (await AlreadyCancelled(opKey, key, t)) return null;
        var zone = await _clock.GetZoneAsync(t);
        var clientId = await FindLedgerClient(key, t) ?? throw StudioException.NotFound($"Booking {bookingId} was not found.");

        var today = _clock.Now(zone).DateTime.Date;
        var appt = await FindAppointment(clientId, today.AddDays(-1), today.AddDays(CancelWindowDays),
                       a => a.Id == bookingId && string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase),
                       [checked((int)bookingId)], zone, t)
                   ?? throw StudioException.NotFound($"Booking {bookingId} was not found.");
        if (IsCancelled(appt)) return null;
        if (appt.StartDateTime is { } s0 && StudioClock.FromWall(s0, zone) <= _clock.Now(zone))
            throw StudioException.Conflict("The session has already started.");

        await ClaimedWrite(opKey, key, async ct =>
        {
            await Write(token => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" }
            }, cancellationToken: ct),
            // a cancelled appointment drops out of the provider's list: absent or marked cancelled both mean it is cancelled
            async s => await FindAppointment(clientId, today.AddDays(-1), today.AddDays(CancelWindowDays),
                           a => a.Id == bookingId && !IsCancelled(a), [checked((int)bookingId)], zone, s) is null
                ? new UpdateAppointmentResponse()
                : null, ct);
            return bookingId.ToString();
        }, t);
        if (appt.SessionTypeId is { } stId && appt.StartDateTime is { } stStart)
            await ForgetClaim($"appt:{key}:{stId}:{StudioClock.FromWall(stStart, zone).UtcDateTime:yyyyMMddHHmm}", CancellationToken.None);
        return null;
    });

    /// <summary>True when this caller's earlier cancellation settled (a retry is a success); another caller's is "not found".</summary>
    private async Task<bool> AlreadyCancelled(string opKey, string key, CancellationToken t)
    {
        var op = await _db.StudioOperations.AsNoTracking().FirstOrDefaultAsync(o => o.Key == opKey, t);
        if (op is null) return false;
        if (op.ClientKey != key) throw StudioException.NotFound("Booking was not found.");
        return op.State == StudioOperation.DONE;
    }
}
