using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    // ---------------------------------------------------------------- 3a / 6. class bookings

    public Task<BookingResult> BookClass(string? userName, ClassBookingRequest request, CancellationToken ct) => Run(async token =>
    {
        var user = await ResolveUser(userName);
        return await BookClassCore(user, request.ClassId, request, admin: false, token);
    }, ct);

    public Task<BookingResult> AdminBookClass(AdminClassBookingRequest request, CancellationToken ct) => Run(async token =>
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("shopper is required.");
        var shopper = await _users.FindByNameAsync(request.Shopper.Trim()) ?? await _users.FindByEmailAsync(request.Shopper.Trim());
        if (shopper is null) throw StudioException.NotFound($"Shopper '{request.Shopper}' does not exist.");
        return await BookClassCore(shopper, request.ClassId, request, admin: true, token);
    }, ct);

    private async Task<BookingResult> BookClassCore(
        ApplicationUser user, int classId, StudioProfile profile, bool admin, CancellationToken ct)
    {
        if (classId <= 0) throw StudioException.BadRequest("classId is required.");
        var zone = await _clock.ZoneAsync(ct);
        var cls = await FindClassAsync(classId, admin, zone, ct);
        if (!TryAnchor(cls, zone, out var start, out var end))
            throw StudioException.Conflict("The class has no schedule and cannot be booked.");

        if (cls.IsCanceled == true) throw StudioException.Conflict("The class is cancelled.");
        if (!admin)
        {
            if (cls.Active == false || cls.ClassDescription?.Active == false || end <= StudioClock.Now(zone))
                throw StudioException.Conflict("The class is not open for booking.");
            if (cls.MaxCapacity is not null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity)
                throw StudioException.Conflict("The class is full.");
            if (cls.IsAvailable == false)
                throw StudioException.Conflict("The class is not open for booking yet.");
        }

        var clientId = await EnsureClientAsync(user, profile, cls.Location?.Id, allowCreate: !admin || HasProfile(profile), ct);

        var (row, owner) = await ClaimBookingAsync(user.Id, StudioBooking.KindClass, classId.ToString(CultureInfo.InvariantCulture), b =>
        {
            b.ClassId = classId;
            b.ClientId = clientId;
            b.StartTime = start;
            b.EndTime = end;
        }, ct);
        if (!owner) return ClassResult(row);

        return await SettleWrite(
            row,
            async () =>
            {
                var response = await _gateway.WithStaffToken(
                    t => _gateway.Client.ClassApi.AddClientToClass(
                        new AddClientToClassOperationRequest
                        {
                            SiteId = Site,
                            Authorization = t,
                            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                        },
                        MindbodyGateway.NoRetry,
                        ct),
                    ct);
                return response.Visit?.Id?.ToString(CultureInfo.InvariantCulture)
                       ?? throw new InvalidOperationException("The studio booked the class but returned no booking id.");
            },
            async rct => (await FindVisitAsync(clientId, classId, start, rct))?.Id?.ToString(CultureInfo.InvariantCulture),
            ClassResultFor(classId, start, end));
    }

    private static bool HasProfile(StudioProfile p) =>
        !string.IsNullOrWhiteSpace(p.StreetAddress) && !string.IsNullOrWhiteSpace(p.City) && p.DateOfBirth is not null;

    private async Task<Class> FindClassAsync(int classId, bool admin, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioClock.Today(zone);
        var (classes, complete) = await _gateway.WithStaffToken(
            t => ClassesAsync(
                t,
                today.AddDays(admin ? -30 : -1),
                today.AddDays(admin ? 365 : LookupHorizonDays),
                [classId],
                admin ? null : true,
                ct),
            ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is not null) return cls;
        if (!complete) throw StudioException.Unavailable("The timetable could not be read in full. Try again.");
        throw StudioException.NotFound($"Class {classId} was not found in the timetable.");
    }

    private async Task<Visit?> FindVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var day = StudioClock.DayOf(classStart);
        var visits = await VisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && v.LateCancelled != true);
    }

    private async Task<List<Visit>> VisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var start = StudioClock.AtSite(from, TimeSpan.FromHours(12), zone);
        var end = StudioClock.AtSite(to, TimeSpan.FromHours(12), zone);
        var (visits, complete) = await _gateway.WithStaffToken(
            t => MindbodyGateway.WalkAsync<Visit>(async (limit, offset) =>
            {
                var r = await _gateway.Client.ClientApi.GetClientVisits(
                    new GetClientVisitsOperationRequest
                    {
                        SiteId = Site,
                        Authorization = t,
                        RequestClientId = clientId,
                        RequestStartDate = start,
                        RequestEndDate = end,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    },
                    null,
                    ct);
                return (r.Visits, r.PaginationResponse?.TotalResults);
            }),
            ct);
        if (!complete) throw StudioException.Unavailable("The client's bookings could not be read in full. Try again.");
        return visits;
    }

    private static BookingResult ClassResult(StudioBooking row) =>
        new(row.MindbodyBookingId, "Booked", row.ClassId, null, row.StartTime, row.EndTime);

    private static Func<string, BookingResult> ClassResultFor(int classId, DateTimeOffset s, DateTimeOffset e) =>
        id => new BookingResult(id, "Booked", classId, null, s, e);

    // ---------------------------------------------------------------- 3b. appointment bookings

    public Task<BookingResult> BookAppointment(string? userName, AppointmentBookingRequest request, CancellationToken ct) => Run(async token =>
    {
        var user = await ResolveUser(userName);
        if (request.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.LocationId <= 0) throw StudioException.BadRequest("locationId is required.");
        if (string.IsNullOrWhiteSpace(request.StartTime)) throw StudioException.BadRequest("startTime is required.");
        var zone = await _clock.ZoneAsync(token);
        var start = ParseInstant(request.StartTime, zone);
        if (start <= StudioClock.Now(zone)) throw StudioException.BadRequest("startTime must be in the future.");

        var (sessionTypes, stComplete) = await _gateway.WithStaffToken(t => SessionTypesAsync(t, token), token);
        var sessionType = sessionTypes.FirstOrDefault(s => s.Id == request.SessionTypeId);
        if (sessionType is null)
        {
            if (!stComplete) throw StudioException.Unavailable("The studio's session types could not be read in full. Try again.");
            throw StudioException.NotFound($"Session type {request.SessionTypeId} does not exist.");
        }

        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? 60);
        var staffId = await FindBookableStaffAsync(request, start, zone, token);
        var clientId = await EnsureClientAsync(user, request, request.LocationId, allowCreate: true, token);

        var key = $"{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmm}";
        var end = start.Add(length);
        var (row, owner) = await ClaimBookingAsync(user.Id, StudioBooking.KindAppointment, key, b =>
        {
            b.ClassId = request.SessionTypeId;
            b.ClientId = clientId;
            b.StartTime = start;
            b.EndTime = end;
        }, token);
        BookingResult Result(string id) => new(id, "Booked", null, request.SessionTypeId, start, end);
        if (!owner) return Result(row.MindbodyBookingId);

        return await SettleWrite(
            row,
            async () =>
            {
                var response = await _gateway.WithStaffToken(
                    t => _gateway.Client.AppointmentApi.AddAppointment(
                        new AddAppointmentOperationRequest
                        {
                            SiteId = Site,
                            Authorization = t,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = request.LocationId,
                                SessionTypeId = request.SessionTypeId,
                                StaffId = staffId,
                                StartDateTime = start,
                            },
                        },
                        MindbodyGateway.NoRetry,
                        token),
                    token);
                return response.Appointment?.Id?.ToString(CultureInfo.InvariantCulture)
                       ?? throw new InvalidOperationException("The studio booked the session but returned no booking id.");
            },
            async rct => (await FindAppointmentAsync(clientId, request.SessionTypeId, start, rct))?.Id?.ToString(CultureInfo.InvariantCulture),
            Result);
    }, ct);

    private async Task<long> FindBookableStaffAsync(AppointmentBookingRequest request, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = StudioClock.DayOf(start);
        var from = StudioClock.AtSite(day.AddDays(-1), TimeSpan.FromHours(12), zone);
        var to = StudioClock.AtSite(day.AddDays(1), TimeSpan.FromHours(12), zone);
        var (items, complete) = await _gateway.WithStaffToken(
            t => MindbodyGateway.WalkAsync<Availability>(async (limit, offset) =>
            {
                var r = await _gateway.Client.AppointmentApi.GetBookableItems(
                    new GetBookableItemsOperationRequest
                    {
                        SiteId = Site,
                        Authorization = t,
                        RequestSessionTypeIds = [request.SessionTypeId],
                        RequestLocationIds = [request.LocationId],
                        RequestStaffIds = request.StaffId is null ? null : [request.StaffId.Value],
                        RequestStartDate = from,
                        RequestEndDate = to,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    },
                    null,
                    ct);
                return (r.Availabilities, r.PaginationResponse?.TotalResults);
            }),
            ct);

        foreach (var a in items)
        {
            if (a.StartDateTime is null || a.EndDateTime is null || a.Staff?.Id is null) continue;
            var s = StudioClock.ToSite(a.StartDateTime.Value, zone);
            var e = StudioClock.ToSite(a.EndDateTime.Value, zone);
            var latest = a.BookableEndDateTime is null ? e : StudioClock.ToSite(a.BookableEndDateTime.Value, zone);
            if (s <= start && start <= latest && start < e) return a.Staff.Id.Value;
        }

        // a capped walk is never read as "nobody is free"
        if (!complete) throw StudioException.Unavailable("Trainer availability could not be read in full. Try again.");
        throw StudioException.Conflict("No trainer is free at that time. Pick another time from the session times.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTimeOffset start, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var day = StudioClock.DayOf(start);
        var list = await AppointmentsAsync(clientId, null, day.AddDays(-1), day.AddDays(1), zone, ct);
        return list.FirstOrDefault(a =>
            a.SessionTypeId == sessionTypeId
            && a.StartDateTime is not null
            && StudioClock.ToSite(a.StartDateTime.Value, zone) == start
            && a.Status?.Value is not ("Cancelled" or "LateCancelled"));
    }

    private async Task<List<Appointment>> AppointmentsAsync(
        string? clientId, int? appointmentId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = StudioClock.AtSite(from, TimeSpan.FromHours(12), zone);
        var end = StudioClock.AtSite(to, TimeSpan.FromHours(12), zone);
        var (items, complete) = await _gateway.WithStaffToken(
            t => MindbodyGateway.WalkAsync<Appointment>(async (limit, offset) =>
            {
                var r = await _gateway.Client.AppointmentApi.GetStaffAppointments(
                    new GetStaffAppointmentsOperationRequest
                    {
                        SiteId = Site,
                        Authorization = t,
                        RequestClientId = clientId,
                        RequestAppointmentIds = appointmentId is null ? null : [appointmentId.Value],
                        RequestStartDate = start,
                        RequestEndDate = end,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    },
                    null,
                    ct);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            }),
            ct);
        if (!complete) throw StudioException.Unavailable("The appointments could not be read in full. Try again.");
        return items;
    }

    private static DateTimeOffset ParseInstant(string text, TimeZoneInfo zone)
    {
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            throw StudioException.BadRequest("startTime must be an ISO-8601 date-time like 2026-01-31T09:00:00-05:00.");
        if (parsed.Kind == DateTimeKind.Unspecified)
        {
            var local = DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }

        return TimeZoneInfo.ConvertTime(new DateTimeOffset(parsed), zone);
    }

    // ---------------------------------------------------------------- 4. cancel

    public Task<CancelResult> CancelClassBooking(string? userName, string bookingId, CancellationToken ct) => Run(async token =>
    {
        var user = await ResolveUser(userName);
        if (!int.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var visitId))
            throw StudioException.NotFound("Booking not found.");
        var clientId = await OwnClientId(user, token);

        var done = await ReadBookingRow(user.Id, StudioBooking.KindClassCancel, bookingId, token);
        if (done?.Status == StudioBooking.Done) return new CancelResult(bookingId, "Cancelled");

        // ownership: the visit must belong to the caller's own studio client
        var booked = await FindBookingByVisit(user.Id, StudioBooking.KindClass, bookingId, token);
        var zone = await _clock.ZoneAsync(token);
        var today = StudioClock.Today(zone);
        var visits = booked?.StartTime is { } st
            ? await VisitsAsync(clientId, StudioClock.DayOf(st).AddDays(-1), StudioClock.DayOf(st).AddDays(1), token)
            : await VisitsAsync(clientId, today.AddDays(-30), today.AddDays(365), token);
        var visit = visits.FirstOrDefault(v => v.Id == visitId && v.ClassId is not null);
        if (visit is null) throw StudioException.NotFound("Booking not found.");
        var classId = visit.ClassId!.Value;

        var (row, owner) = await ClaimBookingAsync(user.Id, StudioBooking.KindClassCancel, bookingId, b =>
        {
            b.ClassId = classId;
            b.ClientId = clientId;
            b.MindbodyBookingId = bookingId;
        }, token);
        if (!owner) return new CancelResult(bookingId, "Cancelled");

        await SettleWrite(
            row,
            async () =>
            {
                await _gateway.WithStaffToken(
                    t => _gateway.Client.ClassApi.RemoveClientFromClass(
                        new RemoveClientFromClassOperationRequest
                        {
                            SiteId = Site,
                            Authorization = t,
                            Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = visitId },
                        },
                        MindbodyGateway.NoRetry,
                        token),
                    token);
                return bookingId;
            },
            async rct =>
            {
                var after = await VisitsAsync(clientId, today.AddDays(-30), today.AddDays(365), rct);
                return after.Any(v => v.Id == visitId && v.LateCancelled != true) ? null : bookingId;
            },
            id => new BookingResult(id, "Cancelled", classId, null, null, null));
        await MarkBookingCancelled(user.Id, StudioBooking.KindClass, classId.ToString(CultureInfo.InvariantCulture), bookingId);
        return new CancelResult(bookingId, "Cancelled");
    }, ct);

    public Task<CancelResult> CancelAppointmentBooking(string? userName, string bookingId, CancellationToken ct) => Run(async token =>
    {
        var user = await ResolveUser(userName);
        if (!int.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var appointmentId))
            throw StudioException.NotFound("Booking not found.");
        var clientId = await OwnClientId(user, token);

        var done = await ReadBookingRow(user.Id, StudioBooking.KindAppointmentCancel, bookingId, token);
        if (done?.Status == StudioBooking.Done) return new CancelResult(bookingId, "Cancelled");

        var zone = await _clock.ZoneAsync(token);
        var today = StudioClock.Today(zone);
        var found = (await AppointmentsAsync(null, appointmentId, today.AddDays(-30), today.AddDays(365), zone, token))
            .FirstOrDefault(a => a.Id == appointmentId);
        if (found is null || !string.Equals(found.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
            throw StudioException.NotFound("Booking not found.");
        if (found.Status?.Value is "Cancelled" or "LateCancelled")
            throw StudioException.Conflict("The appointment is already cancelled.");

        var (row, owner) = await ClaimBookingAsync(user.Id, StudioBooking.KindAppointmentCancel, bookingId, b =>
        {
            b.ClassId = found.SessionTypeId ?? 0;
            b.ClientId = clientId;
            b.MindbodyBookingId = bookingId;
        }, token);
        if (!owner) return new CancelResult(bookingId, "Cancelled");

        await SettleWrite(
            row,
            async () =>
            {
                await _gateway.WithStaffToken(
                    t => _gateway.Client.AppointmentApi.UpdateAppointment(
                        new UpdateAppointmentOperationRequest
                        {
                            SiteId = Site,
                            Authorization = t,
                            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
                        },
                        MindbodyGateway.NoRetry,
                        token),
                    token);
                return bookingId;
            },
            async rct =>
            {
                var after = (await AppointmentsAsync(null, appointmentId, today.AddDays(-30), today.AddDays(365), zone, rct))
                    .FirstOrDefault(a => a.Id == appointmentId);
                return after is null || after.Status?.Value is "Cancelled" or "LateCancelled" ? bookingId : null;
            },
            id => new BookingResult(id, "Cancelled", null, found.SessionTypeId, null, null));
        await MarkBookingCancelled(user.Id, StudioBooking.KindAppointment, null, bookingId);
        return new CancelResult(bookingId, "Cancelled");
    }, ct);

    private async Task<string> OwnClientId(ApplicationUser user, CancellationToken ct)
    {
        var row = await ReadClientRow(user.Id, ct);
        if (row?.Status != StudioClient.Created) throw StudioException.NotFound("Booking not found.");
        return row.MindbodyClientId;
    }

    // ---------------------------------------------------------------- claims

    private Task<StudioBooking?> ReadBookingRow(string userId, string kind, string key, CancellationToken ct) =>
        _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.UserId == userId && b.Kind == kind && b.TargetKey == key, ct);

    private Task<StudioBooking?> FindBookingByVisit(string userId, string kind, string bookingId, CancellationToken ct) =>
        _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.UserId == userId && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);

    /// <summary>
    /// Writes the claim before the SDK call. The primary key refuses a second claim; the second caller then
    /// waits for the first to settle and gets its result. A cancelled, unknown or abandoned claim is taken over.
    /// </summary>
    private async Task<(StudioBooking Row, bool Owner)> ClaimBookingAsync(
        string userId, string kind, string key, Action<StudioBooking> init, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await ReadBookingRow(userId, kind, key, ct);
            if (row is null)
            {
                var entity = new StudioBooking { UserId = userId, Kind = kind, TargetKey = key, Status = StudioBooking.Pending };
                init(entity);
                _db.StudioBookings.Add(entity);
                try
                {
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return (entity, true);
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
                {
                    _db.Entry(entity).State = EntityState.Detached;
                    continue;
                }
            }

            if (row.Status == StudioBooking.Done) return (row, false);

            var takeOver = row.Status is StudioBooking.Cancelled or StudioBooking.Unknown
                           || (row.Status == StudioBooking.Pending && row.UpdatedUtc < DateTime.UtcNow - StalePending);
            if (takeOver)
            {
                var tracked = await _db.StudioBookings.FirstOrDefaultAsync(
                    b => b.UserId == userId && b.Kind == kind && b.TargetKey == key, ct);
                if (tracked is null || tracked.Token != row.Token) continue;
                init(tracked);
                tracked.Status = StudioBooking.Pending;
                tracked.MindbodyBookingId = string.Empty;
                tracked.Token = Guid.NewGuid().ToString("N");
                tracked.UpdatedUtc = DateTime.UtcNow;
                try
                {
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return (tracked, true);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(tracked).State = EntityState.Detached;
                    continue;
                }
            }

            if (DateTime.UtcNow - started > PollBudget)
                throw StudioException.Conflict("The same request is still in progress. Try again in a moment.");
            await Task.Delay(250, ct);
        }
    }

    /// <summary>
    /// Runs the write behind its claim and settles the outcome in the failing write's own catch:
    /// re-read the studio, adopt what is there, release the claim when it is certain nothing happened,
    /// and record an unknown outcome when even the re-read fails.
    /// </summary>
    private async Task<BookingResult> SettleWrite(
        StudioBooking row, Func<Task<string>> write, Func<CancellationToken, Task<string?>> reread, Func<string, BookingResult> result)
    {
        try
        {
            var id = await write();
            await SettleRow(row, StudioBooking.Done, id);
            _logger.LogInformation("Studio {Kind} claim {Key} done", row.Kind, row.TargetKey);
            return result(id);
        }
        catch (Exception ex)
        {
            string? found = null;
            var readOk = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                found = await reread(cts.Token);
                readOk = true;
            }
            catch (Exception)
            {
                // the re-read failed too
            }

            if (found is not null)
            {
                await SettleRow(row, StudioBooking.Done, found);
                return result(found);
            }

            if (readOk || MindbodyGateway.IsRefusal(ex))
            {
                await SettleRow(row, StudioBooking.Cancelled, string.Empty);
                throw;
            }

            await SettleRow(row, StudioBooking.Unknown, string.Empty);
            _logger.LogWarning("Studio {Kind} claim {Key} outcome unknown", row.Kind, row.TargetKey);
            throw StudioException.Unavailable("The outcome is being confirmed with the studio. Repeat the request in a moment.");
        }
    }

    private async Task SettleRow(StudioBooking row, string status, string bookingId)
    {
        row.Status = status;
        row.UpdatedUtc = DateTime.UtcNow;
        if (!string.IsNullOrEmpty(bookingId)) row.MindbodyBookingId = bookingId;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Studio claim {Kind}/{Key} was taken over while settling", row.Kind, row.TargetKey);
        }
    }

    /// <summary>After a cancel, the booking claim no longer blocks booking the same thing again.</summary>
    private async Task MarkBookingCancelled(string userId, string kind, string? key, string bookingId)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.UserId == userId && b.Kind == kind && b.MindbodyBookingId == bookingId && (key == null || b.TargetKey == key));
        if (row is null) return;
        row.Status = StudioBooking.Cancelled;
        row.Token = Guid.NewGuid().ToString("N");
        row.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // another caller already moved it on
        }
    }
}
