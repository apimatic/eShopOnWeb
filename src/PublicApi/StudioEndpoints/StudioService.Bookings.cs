using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using AppointmentStatus = MindbodyPublicApi.Models.Enums.Status;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed partial class StudioService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";

    // ================================================================== classes: book

    /// <summary>A shopper books a place in a class.</summary>
    public async Task<(StudioBookingDto Booking, bool Replay)> BookClassAsync(ApplicationUser user, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId <= 0) throw new StudioException(400, "'classId' is required.");
        using var d = Deadlines.Start(ct);
        return await BookClassCoreAsync(user, request.ClassId, request, admin: false, d);
    }

    /// <summary>Front-desk booking of a shopper into any class in the timetable.</summary>
    public async Task<(StudioBookingDto Booking, bool Replay)> BookClassForShopperAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId <= 0) throw new StudioException(400, "'classId' is required.");
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' (user name or e-mail) is required.");
        var user = await _users.FindByNameAsync(request.Shopper) ?? await _users.FindByEmailAsync(request.Shopper);
        if (user is null) throw new StudioException(404, "No such shopper.");
        using var d = Deadlines.Start(ct);
        return await BookClassCoreAsync(user, request.ClassId, request, admin: true, d);
    }

    private async Task<(StudioBookingDto, bool)> BookClassCoreAsync(ApplicationUser user, int classId, NewClientDetails details, bool admin, Deadlines d)
    {
        var key = $"{user.Id}|{ClassKind}|{classId}";
        var zone = await _clock.ZoneAsync(d.Work);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            // A retried request finds its earlier success here, before anything else is checked.
            var done = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key && b.State == StudioStates.Booked, d.Settle);
            if (done is not null) return (ToDto(done), true);

            var cls = await FindClassAsync(classId, admin ? 31 : 0, zone, d.Work)
                      ?? throw new StudioException(404, "No such class in the timetable.");
            var start = SiteClock.FromSiteWallClock(cls.StartDateTime!.Value.DateTime, zone);
            var end = SiteClock.FromSiteWallClock(cls.EndDateTime!.Value.DateTime, zone);
            if (admin)
            {
                if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
            }
            else if (AttendableReason(cls, start, SiteClock.ToSite(DateTimeOffset.UtcNow, zone)) is { } reason)
            {
                throw new StudioException(reason.Contains("full") ? 409 : 422, reason);
            }

            var clientId = await EnsureClientAsync(user, details, d);

            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key, d.Settle);
            if (row is { State: StudioStates.Pending })
            {
                // Someone (an earlier try of this same request) already holds the claim.
                var visit = await FindClassVisitAsync(clientId, classId, start, d.Settle);
                if (visit is not null) { await MarkBooked(row, visit.Id, cls, start, end, d.Settle); return (ToDto(row), true); }
                if (DateTime.UtcNow - row.CreatedUtc < PendingTakeover)
                {
                    // The same request is still in flight: wait for its outcome instead of failing the retry.
                    var settled = await WaitForBookingAsync(key, d.Settle);
                    if (settled is not null) return (ToDto(settled), true);
                    continue;
                }
                _db.StudioBookings.Remove(row); // stale claim: release it and take it over
                if (!await TrySave(d.Settle)) continue;
                row = null;
            }
            if (row is { State: StudioStates.Cancelled })
            {
                // A cancelled booking may be booked again: the same row is claimed anew.
                row.State = StudioStates.Pending;
                row.MindbodyId = null;
                row.CreatedUtc = DateTime.UtcNow;
                if (!await TrySave(d.Settle)) continue;
            }
            else if (row is null)
            {
                row = new StudioBooking
                {
                    BookingKey = key, UserId = user.Id, Kind = ClassKind, State = StudioStates.Pending,
                    TargetId = classId, StartTime = start, EndTime = end, CreatedUtc = DateTime.UtcNow,
                };
                _db.StudioBookings.Add(row);
                if (!await TrySave(d.Settle)) continue; // lost the claim race: start over, the winner's result is read above
            }

            // ---- claim held: now (and only now) the one write to Mindbody
            long? visitId;
            try
            {
                var response = await _gateway.Write(call => call.Client.ClassApi.AddClientToClass(
                    new AddClientToClassOperationRequest
                    {
                        SiteId = call.SiteId,
                        Authorization = call.Token,
                        Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                    }, call.Options, call.Ct), d.Work);
                visitId = response.Visit?.Id;
                if (visitId is null) throw new StudioException(502, "The studio system did not confirm the booking.", outcomeUnknown: true);
            }
            catch (StudioException ex)
            {
                // Settle: did the booking land anyway (a lost answer, or "already booked")?
                VisitWithWaitlistInfo? visit = null;
                var read = false;
                try { visit = await FindClassVisitAsync(clientId, classId, start, d.Settle); read = true; }
                catch (StudioException) { }
                if (visit is not null)
                {
                    await MarkBooked(row, visit.Id, cls, start, end, d.Settle);
                    return (ToDto(row), false);
                }
                if (!ex.OutcomeUnknown || read)
                {
                    _db.StudioBookings.Remove(row); // not booked: release the claim so a retry can book
                    await TrySave(d.Settle);
                }
                throw; // outcome still unknown: the claim stays Pending and the next try settles it
            }

            await MarkBooked(row, visitId, cls, start, end, d.Settle);
            return (ToDto(row), false);
        }
        throw new StudioException(409, "This booking is being processed by another request; try again in a moment.");
    }

    private async Task MarkBooked(StudioBooking row, long? mindbodyId, MindbodyPublicApi.Models.Class cls, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        row.State = StudioStates.Booked;
        row.MindbodyId = mindbodyId;
        row.TargetId = cls.Id ?? row.TargetId;
        row.StartTime = start;
        row.EndTime = end;
        await _db.SaveChangesAsync(ct);
    }

    private static StudioBookingDto ToDto(StudioBooking b) =>
        new(b.MindbodyId ?? 0, b.Kind, b.TargetId, b.StartTime, b.EndTime, b.Waitlisted);

    // ================================================================== appointments: book

    public async Task<(StudioBookingDto Booking, bool Replay)> BookAppointmentAsync(ApplicationUser user, AppointmentBookingRequest r, CancellationToken ct)
    {
        if (r.SessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (r.StaffId <= 0) throw new StudioException(400, "'staffId' is required.");
        if (r.LocationId <= 0) throw new StudioException(400, "'locationId' is required.");
        if (r.StartTime == default) throw new StudioException(400, "'startTime' is required (ISO-8601 with offset).");

        using var d = Deadlines.Start(ct);
        var zone = await _clock.ZoneAsync(d.Work);
        var startSite = SiteClock.ToSite(r.StartTime, zone);
        var key = $"{user.Id}|{AppointmentKind}|{r.SessionTypeId}|{r.StaffId}|{r.LocationId}|{r.StartTime.UtcDateTime:O}";

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var done = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key && b.State == StudioStates.Booked, d.Settle);
            if (done is not null) return (ToDto(done), true);

            var type = await RequireAppointmentTypeAsync(r.SessionTypeId, d.Work);
            var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : throw new StudioException(422, "That session type has no set length.");
            await RequireOfferedStartAsync(r, startSite, length, d.Work);
            var end = SiteClock.ToSite(startSite.AddMinutes(length), zone);

            var clientId = await EnsureClientAsync(user, r, d);

            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key, d.Settle);
            if (row is { State: StudioStates.Pending })
            {
                var found = await FindAppointmentAsync(clientId, r.StaffId, r.SessionTypeId, startSite, d.Settle);
                if (found is not null) { await MarkAppointmentBooked(row, found.Id, startSite, end, d.Settle); return (ToDto(row), true); }
                if (DateTime.UtcNow - row.CreatedUtc < PendingTakeover)
                {
                    var settled = await WaitForBookingAsync(key, d.Settle);
                    if (settled is not null) return (ToDto(settled), true);
                    continue;
                }
                _db.StudioBookings.Remove(row);
                if (!await TrySave(d.Settle)) continue;
                row = null;
            }
            if (row is { State: StudioStates.Cancelled })
            {
                row.State = StudioStates.Pending;
                row.MindbodyId = null;
                row.CreatedUtc = DateTime.UtcNow;
                if (!await TrySave(d.Settle)) continue;
            }
            else if (row is null)
            {
                row = new StudioBooking
                {
                    BookingKey = key, UserId = user.Id, Kind = AppointmentKind, State = StudioStates.Pending,
                    TargetId = r.SessionTypeId, StartTime = startSite, EndTime = end, CreatedUtc = DateTime.UtcNow,
                };
                _db.StudioBookings.Add(row);
                if (!await TrySave(d.Settle)) continue;
            }

            long? appointmentId;
            try
            {
                var response = await _gateway.Write(call => call.Client.AppointmentApi.AddAppointment(
                    new AddAppointmentOperationRequest
                    {
                        SiteId = call.SiteId,
                        Authorization = call.Token,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = r.LocationId,
                            SessionTypeId = r.SessionTypeId,
                            StaffId = r.StaffId,
                            // Mindbody reads the wall clock of this value as the studio's local time and mishandles a real
                            // offset (a -08:00 start is refused as "staff not available"), so the wall clock goes out with +00:00.
                            StartDateTime = new DateTimeOffset(startSite.DateTime, TimeSpan.Zero),
                            // No pricing flow exists in this app: never charge a pricing option the shopper did not pick.
                            ApplyPayment = false,
                        },
                    }, call.Options, call.Ct), d.Work);
                appointmentId = response.Appointment?.Id;
                if (appointmentId is null) throw new StudioException(502, "The studio system did not confirm the booking.", outcomeUnknown: true);
            }
            catch (StudioException ex)
            {
                Appointment? found = null;
                var read = false;
                try { found = await FindAppointmentAsync(clientId, r.StaffId, r.SessionTypeId, startSite, d.Settle); read = true; }
                catch (StudioException) { }
                if (found is not null)
                {
                    await MarkAppointmentBooked(row, found.Id, startSite, end, d.Settle);
                    return (ToDto(row), false);
                }
                if (!ex.OutcomeUnknown || read)
                {
                    _db.StudioBookings.Remove(row);
                    await TrySave(d.Settle);
                }
                throw;
            }

            await MarkAppointmentBooked(row, appointmentId, startSite, end, d.Settle);
            return (ToDto(row), false);
        }
        throw new StudioException(409, "This booking is being processed by another request; try again in a moment.");
    }

    private async Task MarkAppointmentBooked(StudioBooking row, long? id, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        row.State = StudioStates.Booked;
        row.MindbodyId = id;
        row.StartTime = start;
        row.EndTime = end;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>The start must be on the session type's start grid and inside a window in which that trainer can take it.</summary>
    private async Task RequireOfferedStartAsync(AppointmentBookingRequest r, DateTimeOffset startSite, int length, CancellationToken ct)
    {
        if (startSite <= DateTimeOffset.UtcNow) throw new StudioException(422, "That start time has already passed.");
        var wall = startSite.DateTime;

        // When the studio publishes start times for this session type, the start must be one of them
        // (a type with none leaves the trainer's availability as the only rule).
        var grid = await StartGridAsync(r.SessionTypeId, ct);
        if (grid.Count > 0 && !grid.Contains(wall.TimeOfDay))
            throw new StudioException(422, "That is not a time a session of this type can start.");

        var day = DateOnly.FromDateTime(wall);
        var zone = await _clock.ZoneAsync(ct);
        var response = await _gateway.Read(call => call.Client.AppointmentApi.GetBookableItems(
            new GetBookableItemsOperationRequest
            {
                SiteId = call.SiteId,
                Authorization = call.Token,
                RequestSessionTypeIds = [r.SessionTypeId],
                RequestStaffIds = [r.StaffId],
                RequestLocationIds = [r.LocationId],
                RequestStartDate = Day(day, zone),
                RequestEndDate = Day(day, zone),
                RequestLimit = 200,
            }, call.Options, call.Ct), ct);

        var offered = (response.Availabilities ?? []).Any(a =>
            a.Staff?.Id == r.StaffId
            && a.Location?.Id == r.LocationId
            && a.StartDateTime is { } from
            && from.DateTime <= wall
            && wall <= (a.BookableEndDateTime?.DateTime ?? a.EndDateTime?.DateTime.AddMinutes(-length) ?? from.DateTime));
        if (!offered)
            throw new StudioException(409, "That trainer is not available for that session at that time.");
    }

    // ================================================================== cancel

    public Task<StudioCancelDto> CancelClassBookingAsync(ApplicationUser user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, ClassKind, bookingId, ct);

    public Task<StudioCancelDto> CancelAppointmentBookingAsync(ApplicationUser user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, AppointmentKind, bookingId, ct);

    private async Task<StudioCancelDto> CancelAsync(ApplicationUser user, string kind, long bookingId, CancellationToken ct)
    {
        if (bookingId <= 0) throw new StudioException(404, "No such booking.");
        using var d = Deadlines.Start(ct);
        var notFound = new StudioException(404, "No such booking.");
        var cancelled = new StudioCancelDto(bookingId, "cancelled");

        var mapping = await _db.StudioClientMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.UserId == user.Id && m.State == StudioStates.Linked, d.Settle);
        if (mapping?.MindbodyClientId is not { Length: > 0 } clientId) throw notFound;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserId == user.Id && b.Kind == kind && b.MindbodyId == bookingId, d.Settle);
            if (row is { State: StudioStates.Cancelled }) return cancelled; // a retried cancel is a success

            // Ownership: our own booking record, else the caller's own schedule at the studio.
            int targetId;
            if (row is not null) targetId = row.TargetId;
            else if (kind == ClassKind)
            {
                var visit = await FindVisitByIdAsync(clientId, bookingId, d.Work) ?? throw notFound;
                targetId = visit.ClassId ?? throw notFound;
            }
            else
            {
                var appt = await FindAppointmentByIdAsync(clientId, bookingId, d.Work) ?? throw notFound;
                if (IsCancelled(appt)) { await RecordCancelled(user, kind, bookingId, appt.SessionTypeId ?? 0, d.Settle); return cancelled; }
                targetId = appt.SessionTypeId ?? 0;
            }

            // Claim, then the one write.
            var claim = new StudioCancelClaim { BookingKey = $"{user.Id}|{kind}-cancel|{bookingId}", CreatedUtc = DateTime.UtcNow };
            _db.StudioCancelClaims.Add(claim);
            if (!await TrySave(d.Settle))
            {
                var existing = await _db.StudioCancelClaims.FirstOrDefaultAsync(c => c.BookingKey == claim.BookingKey, d.Settle);
                if (existing is not null && await CancellationSettled(kind, clientId, bookingId, d.Settle))
                {
                    await RecordCancelled(user, kind, bookingId, targetId, d.Settle);
                    return cancelled;
                }
                if (existing is not null && DateTime.UtcNow - existing.CreatedUtc >= PendingTakeover)
                {
                    _db.StudioCancelClaims.Remove(existing);
                    await TrySave(d.Settle);
                    continue;
                }
                throw new StudioException(409, "This cancellation is already being processed; try again in a moment.");
            }

            try
            {
                if (kind == ClassKind)
                    await _gateway.Write(call => call.Client.ClassApi.RemoveClientFromClass(
                        new RemoveClientFromClassOperationRequest
                        {
                            SiteId = call.SiteId,
                            Authorization = call.Token,
                            Body = new RemoveClientFromClassRequest
                            {
                                ClassId = targetId,
                                ClientId = clientId,
                                VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                                LateCancel = false,
                            },
                        }, call.Options, call.Ct), d.Work);
                else
                    await _gateway.Write(call => call.Client.AppointmentApi.UpdateAppointment(
                        new UpdateAppointmentOperationRequest
                        {
                            SiteId = call.SiteId,
                            Authorization = call.Token,
                            Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                        }, call.Options, call.Ct), d.Work);
            }
            catch (StudioException ex)
            {
                // Settle: it may already be gone (a lost answer), which is what the shopper asked for.
                bool? gone = null;
                try { gone = await CancellationSettled(kind, clientId, bookingId, d.Settle); }
                catch (StudioException) { }
                if (gone == true)
                {
                    await RecordCancelled(user, kind, bookingId, targetId, d.Settle);
                    return cancelled;
                }
                if (gone == false || !ex.OutcomeUnknown)
                {
                    _db.StudioCancelClaims.Remove(claim); // not cancelled: let a retry try again
                    await TrySave(d.Settle);
                }
                throw;
            }

            await RecordCancelled(user, kind, bookingId, targetId, d.Settle);
            return cancelled;
        }
        throw new StudioException(409, "This cancellation is being processed by another request; try again in a moment.");
    }

    private async Task RecordCancelled(ApplicationUser user, string kind, long bookingId, int targetId, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserId == user.Id && b.Kind == kind && b.MindbodyId == bookingId, ct);
        if (row is null)
        {
            row = new StudioBooking
            {
                BookingKey = $"{user.Id}|{kind}|booking-{bookingId}", UserId = user.Id, Kind = kind,
                MindbodyId = bookingId, TargetId = targetId, CreatedUtc = DateTime.UtcNow,
            };
            _db.StudioBookings.Add(row);
        }
        row.State = StudioStates.Cancelled;
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); } // a concurrent retry recorded it first
    }

    private async Task<bool> CancellationSettled(string kind, string clientId, long bookingId, CancellationToken ct)
    {
        if (kind == ClassKind) return await FindVisitByIdAsync(clientId, bookingId, ct) is null;
        var appt = await FindAppointmentByIdAsync(clientId, bookingId, ct);
        return appt is null || IsCancelled(appt);
    }

    private static bool IsCancelled(Appointment a) => a.Status == AppointmentStatus.Cancelled || a.Status == AppointmentStatus.LateCancelled;

    // ================================================================== studio reads used to settle writes

    private async Task<List<VisitWithWaitlistInfo>> ScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var (visits, complete) = await Walk<VisitWithWaitlistInfo>(async (offset, limit) =>
        {
            var response = await _gateway.Read(call => call.Client.ClientApi.GetClientSchedule(
                new GetClientScheduleOperationRequest
                {
                    SiteId = call.SiteId,
                    Authorization = call.Token,
                    RequestClientId = clientId,
                    RequestStartDate = Day(from, zone),
                    RequestEndDate = Day(to, zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, call.Options, call.Ct), ct);
            return (response.Visits, response.PaginationResponse);
        }, ct);
        // "Not found" is only an answer when the whole schedule was read.
        if (!complete) throw new StudioException(503, "The schedule could not be read in full; try again.");
        return visits;
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(classStart.DateTime);
        var visits = await ScheduleAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id is not null);
    }

    private async Task<VisitWithWaitlistInfo?> FindVisitByIdAsync(string clientId, long visitId, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(SiteClock.SiteToday(await _clock.ZoneAsync(ct)));
        var visits = await ScheduleAsync(clientId, today, today.AddDays(366), ct);
        return visits.FirstOrDefault(v => v.Id == visitId && v.ClassId is not null);
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, long staffId, int sessionTypeId, DateTimeOffset startSite, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startSite.DateTime);
        var zone = await _clock.ZoneAsync(ct);
        var (appointments, complete) = await Walk<Appointment>(async (offset, limit) =>
        {
            var response = await _gateway.Read(call => call.Client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = call.SiteId,
                    Authorization = call.Token,
                    RequestClientId = clientId,
                    RequestStaffIds = [staffId],
                    RequestStartDate = Day(day, zone),
                    RequestEndDate = Day(day, zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, call.Options, call.Ct), ct);
            return (response.Appointments, response.PaginationResponse);
        }, ct);
        var match = appointments.FirstOrDefault(a =>
            a.ClientId == clientId && a.SessionTypeId == sessionTypeId && a.StaffId == staffId && !IsCancelled(a)
            && a.StartDateTime is { } s && (s.DateTime == startSite.DateTime || s == startSite));
        if (match is null && !complete) throw new StudioException(503, "The appointments could not be read in full; try again.");
        return match;
    }

    private async Task<Appointment?> FindAppointmentByIdAsync(string clientId, long appointmentId, CancellationToken ct)
    {
        if (appointmentId > int.MaxValue) return null; // the studio's lookup takes 32-bit ids only
        var zone = await _clock.ZoneAsync(ct);
        var today = DateOnly.FromDateTime(SiteClock.SiteToday(zone));
        var response = await _gateway.Read(call => call.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = call.SiteId,
                Authorization = call.Token,
                RequestAppointmentIds = [(int)appointmentId],
                RequestClientId = clientId,
                RequestStartDate = Day(today.AddDays(-1), zone),
                RequestEndDate = Day(today.AddDays(366), zone),
                RequestLimit = PageSize,
            }, call.Options, call.Ct), ct);
        return response.Appointments?.FirstOrDefault(a => a.Id == appointmentId && a.ClientId == clientId);
    }

    // ================================================================== the shopper's studio client

    /// <summary>
    /// The shopper's Mindbody client id. The client is created once per eShop identity: the identity's row
    /// (primary key = user id) is the claim, taken before <c>AddClient</c> is called.
    /// </summary>
    private async Task<string> EnsureClientAsync(ApplicationUser user, NewClientDetails details, Deadlines d)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var map = await _db.StudioClientMappings.FirstOrDefaultAsync(m => m.UserId == user.Id, d.Settle);
            if (map is { State: StudioStates.Linked, MindbodyClientId: { Length: > 0 } linked }) return linked;

            // First booking: the details the studio asks of every new client.
            var email = await ValidateNewClientAsync(user, details, d.Work);

            var existing = await FindExistingClientAsync(details, email, d.Work);
            if (existing is not null)
            {
                if (map is null)
                {
                    map = NewMapping(user, details, StudioStates.Linked, existing);
                    _db.StudioClientMappings.Add(map);
                    if (!await TrySave(d.Settle)) continue;
                }
                else
                {
                    map.State = StudioStates.Linked;
                    map.MindbodyClientId = existing;
                    map.HomeLocationId = details.HomeLocationId!.Value;
                    await _db.SaveChangesAsync(d.Settle);
                }
                return existing;
            }

            if (map is not null)
            {
                if (DateTime.UtcNow - map.CreatedUtc < PendingTakeover)
                {
                    // Another request of this shopper is creating the client: wait for it rather than fail.
                    var linkedId = await WaitForClientAsync(user.Id, d.Settle);
                    if (linkedId is not null) return linkedId;
                    continue;
                }
                _db.StudioClientMappings.Remove(map); // stale claim: release and take over
                await TrySave(d.Settle);
                continue;
            }

            map = NewMapping(user, details, StudioStates.Pending, null);
            _db.StudioClientMappings.Add(map);
            if (!await TrySave(d.Settle)) continue; // lost the race: the winner's row is read on the next pass

            string? created;
            try
            {
                var response = await _gateway.Write(call => call.Client.ClientApi.AddClient(
                    new AddClientOperationRequest
                    {
                        SiteId = call.SiteId,
                        Authorization = call.Token,
                        Body = new AddClientRequest
                        {
                            FirstName = details.FirstName!.Trim(),
                            LastName = details.LastName!.Trim(),
                            Email = email,
                            AddressLine1 = details.StreetAddress!.Trim(),
                            City = details.City!.Trim(),
                            State = details.State!.Trim(),
                            PostalCode = details.PostalCode!.Trim(),
                            BirthDate = new DateTimeOffset(details.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                            MobilePhone = details.MobilePhone!.Trim(),
                            ReferredBy = details.ReferredBy,
                            HomeLocation = new MindbodyPublicApi.Models.Location { Id = details.HomeLocationId },
                        },
                    }, call.Options, call.Ct), d.Work);
                created = response.Client?.Id;
                if (string.IsNullOrWhiteSpace(created))
                    throw new StudioException(502, "The studio system did not create the client.", outcomeUnknown: true);
            }
            catch (StudioException ex)
            {
                string? found = null;
                try { found = await FindExistingClientAsync(details, email, d.Settle); }
                catch (StudioException) { }
                if (found is null)
                {
                    if (!ex.OutcomeUnknown)
                    {
                        _db.StudioClientMappings.Remove(map);
                        await TrySave(d.Settle);
                    }
                    throw; // outcome unknown: the claim stays Pending; a later try finds the client or takes the claim over
                }
                created = found;
            }

            map.State = StudioStates.Linked;
            map.MindbodyClientId = created;
            await _db.SaveChangesAsync(d.Settle);
            return created!;
        }
        throw new StudioException(409, "Your studio account is being set up; try again in a moment.");
    }

    private static StudioClientMapping NewMapping(ApplicationUser user, NewClientDetails details, string state, string? clientId) =>
        new()
        {
            UserId = user.Id, State = state, MindbodyClientId = clientId,
            HomeLocationId = details.HomeLocationId ?? 0, CreatedUtc = DateTime.UtcNow,
        };

    /// <summary>A client with this identity's name and e-mail already known to the studio (e.g. created at the front desk).</summary>
    private async Task<string?> FindExistingClientAsync(NewClientDetails details, string email, CancellationToken ct)
    {
        var response = await _gateway.Read(call => call.Client.ClientApi.GetClientDuplicates(
            new GetClientDuplicatesOperationRequest
            {
                SiteId = call.SiteId,
                Authorization = call.Token,
                RequestFirstName = details.FirstName!.Trim(),
                RequestLastName = details.LastName!.Trim(),
                RequestEmail = email,
                RequestLimit = PageSize,
            }, call.Options, call.Ct), ct);
        var matches = (response.ClientDuplicates ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.Id) && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Id!)
            .Distinct()
            .ToList();
        if (matches.Count > 1)
            throw new StudioException(409, "More than one studio client matches your name and e-mail; please ask the front desk to link your account.");
        return matches.FirstOrDefault();
    }

    /// <summary>Checks what the studio asks of a new client; returns the e-mail to register.</summary>
    private async Task<string> ValidateNewClientAsync(ApplicationUser user, NewClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(d.LastName)) missing.Add("lastName");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs your studio client details. Missing: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "'dateOfBirth' cannot be in the future.");
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(422, "Your account has no e-mail address, which the studio needs.");

        // The home location and the referral must be ones the studio offers.
        var (locations, locComplete) = await Walk<MindbodyPublicApi.Models.Location>(async (offset, limit) =>
        {
            var response = await _gateway.Read(call => call.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = call.SiteId, Authorization = call.Token, RequestLimit = limit, RequestOffset = offset },
                call.Options, call.Ct), ct);
            return (response.Locations, response.PaginationResponse);
        }, ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
        {
            if (!locComplete) throw new StudioException(503, "The studio's locations could not be read in full; try again.");
            throw new StudioException(422, "That is not one of the studio's locations.");
        }

        var referrals = await _gateway.Read(call => call.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = call.SiteId, Authorization = call.Token, RequestIncludeInactive = false },
            call.Options, call.Ct), ct);
        var referral = (referrals.ReferralTypes ?? []).FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(422, "'referredBy' must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        d.ReferredBy = referral;

        // Fields the studio requires that this app does not collect cannot be satisfied.
        var required = await _gateway.Read(call => call.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = call.SiteId, Authorization = call.Token }, call.Options, call.Ct), ct);
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !collected.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio requires details this app cannot collect: " + string.Join(", ", unmet) + ".");
        return email;
    }

    /// <summary>Waits (briefly) for a claim held by a request still in flight; null once the claim is released.</summary>
    private async Task<StudioBooking?> WaitForBookingAsync(string key, CancellationToken ct)
    {
        for (var i = 0; i < 25; i++)
        {
            await Task.Delay(400, ct);
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (row is null) return null;
            if (row.State == StudioStates.Booked) return row;
            if (row.State == StudioStates.Cancelled) return null;
        }
        throw new StudioException(409, "This booking is still being processed; try again in a moment.");
    }

    private async Task<string?> WaitForClientAsync(string userId, CancellationToken ct)
    {
        for (var i = 0; i < 25; i++)
        {
            await Task.Delay(400, ct);
            var map = await _db.StudioClientMappings.AsNoTracking().FirstOrDefaultAsync(m => m.UserId == userId, ct);
            if (map is null) return null;
            if (map.State == StudioStates.Linked && !string.IsNullOrEmpty(map.MindbodyClientId)) return map.MindbodyClientId;
        }
        throw new StudioException(409, "Your studio account is still being set up; try again in a moment.");
    }

    /// <summary>Saves; false when the store refused it as a duplicate claim (primary key), after dropping the failed change.</summary>
    private async Task<bool> TrySave(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex)
        {
            _logger.LogInformation("A studio claim was refused by the store ({Reason}).", ex.GetType().Name);
            _db.ChangeTracker.Clear();
            return false;
        }
    }
}
