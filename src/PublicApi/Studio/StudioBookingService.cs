using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Books and cancels. Every write follows the same order: claim (a row whose primary key refuses a second claim) → Mindbody call
/// → record the result. A repeated request therefore never reaches Mindbody twice, and answers success when the first one worked.
/// </summary>
public sealed class StudioBookingService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";
    private static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(30);

    private readonly MindbodyGateway _mb;
    private readonly SiteClock _clock;
    private readonly StudioScheduleService _schedule;
    private readonly StudioClientService _clients;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(MindbodyGateway mb, SiteClock clock, StudioScheduleService schedule, StudioClientService clients,
        AppIdentityDbContext db, ILogger<StudioBookingService> logger)
    {
        _mb = mb;
        _clock = clock;
        _schedule = schedule;
        _clients = clients;
        _db = db;
        _logger = logger;
    }

    private static string ClassKey(string userId, int classId) => $"u:{userId}|class:{classId}";

    private static string AppointmentKey(string userId, int sessionTypeId, long staffId, DateTime localStart) =>
        $"u:{userId}|appt:{sessionTypeId}|{staffId}|{localStart:yyyyMMddTHHmm}";

    // =================================================================================================================
    // Classes
    // =================================================================================================================

    /// <summary>Books a class for the user. <paramref name="asStaff"/> lifts the shoppers' visibility rules (staff may book any timetable class).</summary>
    public async Task<StudioBookingResponse> BookClassAsync(StudioUser user, int classId, StudioProfile? profile, bool asStaff, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var key = ClassKey(user.UserId, classId);

        for (var round = 0; ; round++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (row is { State: StudioStates.Booked }) return ClassResponse(row, zone);
            if (row is { State: StudioStates.Cancelled })
            {
                await RemoveBookingRowsAsync(row, ct);
                row = null;
            }

            if (row is { State: StudioStates.Pending })
            {
                var settled = await SettleClassPendingAsync(row, user, zone, ct);
                if (settled is not null) return settled;
                if (round > 0) throw new StudioException(409, "Your booking is still being made; try again in a moment.", "InProgress");
                continue;
            }

            return await BookNewClassAsync(user, classId, profile, asStaff, zone, key, ct);
        }
    }

    private async Task<StudioBookingResponse> BookNewClassAsync(StudioUser user, int classId, StudioProfile? profile, bool asStaff,
        TimeZoneInfo zone, string key, CancellationToken ct)
    {
        var cls = await _schedule.FindClassAsync(classId, ct)
            ?? throw new StudioException(404, "That class is not on the timetable.", "ClassNotFound");

        if (cls.IsCanceled == true || cls.StartDateTime is null)
            throw new StudioException(409, "That class has been cancelled.", "ClassCancelled");

        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        if (!asStaff)
        {
            var programs = await _schedule.GetOnlineClassProgramIdsAsync(ct);
            var full = (cls.WebCapacity is { } wc && (cls.WebBooked ?? 0) >= wc) || (cls.MaxCapacity is { } mc && (cls.TotalBooked ?? 0) >= mc);
            if (full && cls.Active == true && cls.WebCapacity is > 0)
                throw new StudioException(409, "That class is full.", "ClassFull");
            if (!StudioScheduleService.IsAttendable(cls, programs, nowLocal))
                throw new StudioException(404, "That class is not open for booking.", "ClassNotBookable");
        }
        else
        {
            if (cls.MaxCapacity is { } mc && (cls.TotalBooked ?? 0) >= mc)
                throw new StudioException(409, "That class is full.", "ClassFull");
        }

        var clientId = await _clients.EnsureClientAsync(user, profile, allowCreate: true, ct);

        var row = new StudioBooking
        {
            BookingKey = key, UserId = user.UserId, Kind = ClassKind, ClassId = classId,
            LocalStart = cls.StartDateTime.Value.DateTime, LocalEnd = (cls.EndDateTime ?? cls.StartDateTime).Value.DateTime, State = StudioStates.Pending, UpdatedUtc = DateTimeOffset.UtcNow,
        };
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Someone else claimed this booking between our read and our claim.
            _db.Entry(row).State = EntityState.Detached;
            var winner = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (winner is { State: StudioStates.Booked }) return ClassResponse(winner, zone);
            throw new StudioException(409, "Your booking is still being made; try again in a moment.", "InProgress");
        }

        try
        {
            var response = await _mb.CallAsync((t, k) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, Waitlist = false, SendEmail = false },
            }, MindbodyGateway.NoRetry, k), write: true, ct);

            var visit = response.Visit;
            if (visit?.Id is null)
                throw new StudioException(422, "The studio did not confirm the booking.", "NotBooked");
            if (visit.WaitlistEntryId is not null)
                throw new StudioException(409, "That class is full.", "ClassFull");

            row.ProviderBookingId = visit.Id;
            row.State = StudioStates.Booked;
            row.UpdatedUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            return ClassResponse(row, zone);
        }
        catch (StudioOutcomeUnknownException ex)
        {
            using var settle = new CancellationTokenSource(MindbodyGateway.SettleBudget);
            try
            {
                var visitId = await FindClassVisitAsync(clientId, classId, row.LocalStart!.Value, settle.Token);
                if (visitId is not null)
                {
                    row.ProviderBookingId = visitId;
                    row.State = StudioStates.Booked;
                    row.UpdatedUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return ClassResponse(row, zone);
                }

                await ReleaseClaimAsync(row);
            }
            catch (StudioException)
            {
                _logger.LogError("Could not settle class booking {Key}; the claim stays pending", key);
            }

            throw new StudioException(503, "The studio did not confirm the booking in time; please try again.", "OutcomeUnknown", ex);
        }
        catch (StudioException)
        {
            await ReleaseClaimAsync(row);
            throw;
        }
    }

    /// <summary>A claim left pending by an answer that never arrived: ask the studio. Null when the class is not booked.</summary>
    private async Task<StudioBookingResponse?> SettleClassPendingAsync(StudioBooking row, StudioUser user, TimeZoneInfo zone, CancellationToken ct)
    {
        var clientId = await _clients.EnsureClientAsync(user, null, allowCreate: false, ct);
        var visitId = await FindClassVisitAsync(clientId, row.ClassId!.Value, row.LocalStart!.Value, ct);
        if (visitId is not null)
        {
            row.ProviderBookingId = visitId;
            row.State = StudioStates.Booked;
            row.UpdatedUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return ClassResponse(row, zone);
        }

        if (DateTimeOffset.UtcNow - row.UpdatedUtc < PendingGrace)
            throw new StudioException(409, "Your booking is still being made; try again in a moment.", "InProgress");

        await ReleaseClaimAsync(row);
        return null;
    }

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, DateTime localStart, CancellationToken ct)
    {
        var (from, to) = ReReadWindow(localStart);
        var r = await _mb.CallAsync((t, k) => _mb.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestClientId = clientId, RequestStartDate = from, RequestEndDate = to,
            RequestLimit = 200,
        }, cancellationToken: k), write: false, ct);
        return r.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    private static StudioBookingResponse ClassResponse(StudioBooking row, TimeZoneInfo zone) => new()
    {
        BookingId = row.ProviderBookingId!.Value.ToString(),
        Kind = ClassKind,
        Status = "booked",
        StartTime = row.LocalStart is { } s ? SiteClock.Stamp(s, zone) : null,
        EndTime = row.LocalEnd is { } e ? SiteClock.Stamp(e, zone) : null,
    };

    // =================================================================================================================
    // Appointments
    // =================================================================================================================

    public async Task<StudioBookingResponse> BookAppointmentAsync(StudioUser user, BookAppointmentRequest request, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var localStart = TimeZoneInfo.ConvertTime(request.StartTime, zone).DateTime;
        var key = AppointmentKey(user.UserId, request.SessionTypeId, request.StaffId, localStart);

        for (var round = 0; ; round++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (row is { State: StudioStates.Booked }) return AppointmentResponse(row, zone);
            if (row is { State: StudioStates.Cancelled })
            {
                await RemoveBookingRowsAsync(row, ct);
                row = null;
            }

            if (row is { State: StudioStates.Pending })
            {
                var settled = await SettleAppointmentPendingAsync(row, user, request, localStart, zone, ct);
                if (settled is not null) return settled;
                if (round > 0) throw new StudioException(409, "Your booking is still being made; try again in a moment.", "InProgress");
                continue;
            }

            return await BookNewAppointmentAsync(user, request, localStart, zone, key, ct);
        }
    }

    private async Task<StudioBookingResponse> BookNewAppointmentAsync(StudioUser user, BookAppointmentRequest request, DateTime localStart,
        TimeZoneInfo zone, string key, CancellationToken ct)
    {
        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        if (localStart <= nowLocal) throw new StudioException(400, "startTime must be in the future.", "InThePast");

        var type = await _schedule.RequireAppointmentSessionTypeAsync(request.SessionTypeId, ct);
        if (type.ResourceRequired == true)
            throw new StudioException(422, "That session type needs a resource and can't be booked online.", "ResourceRequired");

        var locations = await _schedule.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != request.LocationId))
            throw new StudioException(400, "locationId is not one of the studio's locations.", "InvalidLocation");

        await RequireBookableAsync(request, localStart, ct);

        var clientId = await _clients.EnsureClientAsync(user, request.Profile, allowCreate: true, ct);

        var row = new StudioBooking
        {
            BookingKey = key, UserId = user.UserId, Kind = AppointmentKind, StaffId = request.StaffId, LocalStart = localStart,
            LocalEnd = type.DefaultTimeLength is { } len ? localStart.AddMinutes(len) : null,
            State = StudioStates.Pending, UpdatedUtc = DateTimeOffset.UtcNow,
        };
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(row).State = EntityState.Detached;
            var winner = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (winner is { State: StudioStates.Booked }) return AppointmentResponse(winner, zone);
            throw new StudioException(409, "Your booking is still being made; try again in a moment.", "InProgress");
        }

        try
        {
            var response = await _mb.CallAsync((t, k) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId, LocationId = request.LocationId, SessionTypeId = request.SessionTypeId, StaffId = request.StaffId,
                    StartDateTime = new DateTimeOffset(localStart, TimeSpan.Zero), SendEmail = false,
                },
            }, MindbodyGateway.NoRetry, k), write: true, ct);

            var appointment = response.Appointment;
            if (appointment?.Id is null)
                throw new StudioException(422, "The studio did not confirm the booking.", "NotBooked");

            row.ProviderBookingId = appointment.Id;
            row.State = StudioStates.Booked;
            row.UpdatedUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            return AppointmentResponse(row, zone);
        }
        catch (StudioOutcomeUnknownException ex)
        {
            using var settle = new CancellationTokenSource(MindbodyGateway.SettleBudget);
            try
            {
                var id = await FindAppointmentAsync(clientId, request.StaffId, request.SessionTypeId, localStart, settle.Token);
                if (id is not null)
                {
                    row.ProviderBookingId = id;
                    row.State = StudioStates.Booked;
                    row.UpdatedUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return AppointmentResponse(row, zone);
                }

                await ReleaseClaimAsync(row);
            }
            catch (StudioException)
            {
                _logger.LogError("Could not settle appointment booking {Key}; the claim stays pending", key);
            }

            throw new StudioException(503, "The studio did not confirm the booking in time; please try again.", "OutcomeUnknown", ex);
        }
        catch (StudioException)
        {
            await ReleaseClaimAsync(row);
            throw;
        }
    }

    /// <summary>The (trainer, place, start) must lie inside an availability the studio reports for that session type.</summary>
    private async Task RequireBookableAsync(BookAppointmentRequest request, DateTime localStart, CancellationToken ct)
    {
        var day = new DateTimeOffset(localStart.Date, TimeSpan.Zero);
        var items = await _mb.CallAsync((t, k) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestSessionTypeIds = [request.SessionTypeId],
            RequestLocationIds = [request.LocationId], RequestStaffIds = [request.StaffId],
            RequestStartDate = day, RequestEndDate = day.AddDays(1), RequestLimit = 200,
        }, cancellationToken: k), write: false, ct);

        var ok = items.Availabilities?.Any(a =>
            a.Staff?.Id == request.StaffId && a.Location?.Id == request.LocationId
            && a.StartDateTime is { } s && s.DateTime <= localStart
            && (a.BookableEndDateTime ?? a.EndDateTime) is { } e && localStart <= e.DateTime) == true;
        if (!ok)
        {
            if (items.PaginationResponse?.TotalResults > (items.Availabilities?.Count ?? 0))
                throw new StudioException(503, "The availability could not be fully read; try again.", "StudioIncomplete");
            throw new StudioException(409, "That trainer is not available at that time.", "NotAvailable");
        }
    }

    private async Task<StudioBookingResponse?> SettleAppointmentPendingAsync(StudioBooking row, StudioUser user, BookAppointmentRequest request,
        DateTime localStart, TimeZoneInfo zone, CancellationToken ct)
    {
        var clientId = await _clients.EnsureClientAsync(user, null, allowCreate: false, ct);
        var id = await FindAppointmentAsync(clientId, request.StaffId, request.SessionTypeId, localStart, ct);
        if (id is not null)
        {
            row.ProviderBookingId = id;
            row.State = StudioStates.Booked;
            row.UpdatedUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return AppointmentResponse(row, zone);
        }

        if (DateTimeOffset.UtcNow - row.UpdatedUtc < PendingGrace)
            throw new StudioException(409, "Your booking is still being made; try again in a moment.", "InProgress");

        await ReleaseClaimAsync(row);
        return null;
    }

    private async Task<long?> FindAppointmentAsync(string clientId, long staffId, int sessionTypeId, DateTime localStart, CancellationToken ct)
    {
        var (from, to) = ReReadWindow(localStart);
        var r = await _mb.CallAsync((t, k) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestClientId = clientId, RequestStaffIds = [staffId],
            RequestStartDate = from, RequestEndDate = to, RequestLimit = 200,
        }, cancellationToken: k), write: false, ct);
        return r.Appointments?.FirstOrDefault(a =>
            a.SessionTypeId == sessionTypeId && a.StartDateTime is { } s && s.DateTime == localStart && !IsCancelled(a))?.Id;
    }

    /// <summary>
    /// The studio reads these ranges as instants, so a window of the booking's own day can miss it by the zone offset:
    /// ask for the day before through the day after and match on the booking's own identifiers.
    /// </summary>
    private static (DateTimeOffset From, DateTimeOffset To) ReReadWindow(DateTime localStart) =>
        (new DateTimeOffset(localStart.Date.AddDays(-1), TimeSpan.Zero), new DateTimeOffset(localStart.Date.AddDays(2), TimeSpan.Zero));

    private static bool IsCancelled(Appointment a) =>
        a.Status?.ToString() is { } s && s.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    private static StudioBookingResponse AppointmentResponse(StudioBooking row, TimeZoneInfo zone)
    {
        return new StudioBookingResponse
        {
            BookingId = row.ProviderBookingId!.Value.ToString(),
            Kind = AppointmentKind,
            Status = "booked",
            StartTime = row.LocalStart is { } s ? SiteClock.Stamp(s, zone) : null,
            EndTime = row.LocalEnd is { } e ? SiteClock.Stamp(e, zone) : null,
        };
    }

    // =================================================================================================================
    // Cancelling
    // =================================================================================================================

    public Task CancelClassAsync(StudioUser user, string bookingId, CancellationToken ct) =>
        CancelAsync(user, bookingId, ClassKind, ct);

    public Task CancelAppointmentAsync(StudioUser user, string bookingId, CancellationToken ct) =>
        CancelAsync(user, bookingId, AppointmentKind, ct);

    /// <summary>Cancels one of the shopper's own bookings. Repeating a cancellation that already worked answers success again.</summary>
    private async Task CancelAsync(StudioUser user, string bookingId, string kind, CancellationToken ct)
    {
        if (!long.TryParse(bookingId, out var providerId))
            throw new StudioException(404, "No such booking.", "BookingNotFound");

        // Own booking only: the booking must be one this app recorded for this very shopper.
        var row = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.UserId == user.UserId && b.Kind == kind && b.ProviderBookingId == providerId, ct)
            ?? throw new StudioException(404, "No such booking.", "BookingNotFound");

        if (row.State == StudioStates.Cancelled) return;

        var claim = await ClaimCancelAsync(row, user, kind, ct);
        if (claim is null) return; // an earlier cancellation already went through

        var clientId = await _clients.EnsureClientAsync(user, null, allowCreate: false, ct);
        try
        {
            if (kind == ClassKind)
            {
                await _mb.CallAsync((t, k) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = t,
                    Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = clientId, SendEmail = false },
                }, MindbodyGateway.NoRetry, k), write: true, ct);
            }
            else
            {
                await _mb.CallAsync((t, k) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = providerId, Execute = "cancel", SendEmail = false },
                }, MindbodyGateway.NoRetry, k), write: true, ct);
            }

            await MarkCancelledAsync(row, claim);
        }
        catch (StudioOutcomeUnknownException ex)
        {
            using var settle = new CancellationTokenSource(MindbodyGateway.SettleBudget);
            try
            {
                var stillBooked = kind == ClassKind
                    ? await FindClassVisitAsync(clientId, row.ClassId!.Value, row.LocalStart!.Value, settle.Token) is not null
                    : await IsAppointmentActiveAsync(providerId, row.LocalStart!.Value, settle.Token);
                if (!stillBooked)
                {
                    await MarkCancelledAsync(row, claim);
                    return;
                }

                await ReleaseCancelClaimAsync(claim);
            }
            catch (StudioException)
            {
                _logger.LogError("Could not settle cancellation {Key}; the claim stays pending", row.BookingKey);
            }

            throw new StudioException(503, "The studio did not confirm the cancellation in time; please try again.", "OutcomeUnknown", ex);
        }
        catch (StudioException)
        {
            await ReleaseCancelClaimAsync(claim);
            throw;
        }
    }

    /// <summary>Takes the cancel claim. Null means the booking is already cancelled (or turned out to be so).</summary>
    private async Task<StudioCancelClaim?> ClaimCancelAsync(StudioBooking row, StudioUser user, string kind, CancellationToken ct)
    {
        for (var round = 0; ; round++)
        {
            var claim = new StudioCancelClaim { BookingKey = row.BookingKey, State = StudioStates.Pending, UpdatedUtc = DateTimeOffset.UtcNow };
            _db.StudioCancelClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return claim;
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.StudioCancelClaims.FirstOrDefaultAsync(c => c.BookingKey == row.BookingKey, ct);
            if (existing is null && round < 3) continue;
            if (existing is null) throw new StudioException(409, "Your cancellation is being processed; try again in a moment.", "InProgress");
            if (existing.State == StudioStates.Done)
            {
                await MarkCancelledAsync(row, null);
                return null;
            }

            // Pending: an earlier cancellation whose answer never arrived. Ask the studio what happened.
            var clientId = await _clients.EnsureClientAsync(user, null, allowCreate: false, ct);
            var stillBooked = kind == ClassKind
                ? await FindClassVisitAsync(clientId, row.ClassId!.Value, row.LocalStart!.Value, ct) is not null
                : await IsAppointmentActiveAsync(row.ProviderBookingId!.Value, row.LocalStart!.Value, ct);
            if (!stillBooked)
            {
                await MarkCancelledAsync(row, existing);
                return null;
            }

            if (DateTimeOffset.UtcNow - existing.UpdatedUtc < PendingGrace || round > 0)
                throw new StudioException(409, "Your cancellation is being processed; try again in a moment.", "InProgress");

            await ReleaseCancelClaimAsync(existing);
        }
    }

    private async Task<bool> IsAppointmentActiveAsync(long appointmentId, DateTime localStart, CancellationToken ct)
    {
        var (from, to) = ReReadWindow(localStart);
        var r = await _mb.CallAsync((t, k) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestAppointmentIds = [(int)appointmentId],
            RequestStartDate = from, RequestEndDate = to, RequestLimit = 200,
        }, cancellationToken: k), write: false, ct);
        return r.Appointments?.Any(a => a.Id == appointmentId && !IsCancelled(a)) == true;
    }

    private async Task MarkCancelledAsync(StudioBooking row, StudioCancelClaim? claim)
    {
        row.State = StudioStates.Cancelled;
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        if (claim is not null)
        {
            claim.State = StudioStates.Done;
            claim.UpdatedUtc = DateTimeOffset.UtcNow;
            if (_db.Entry(claim).State == EntityState.Detached) _db.StudioCancelClaims.Update(claim);
        }

        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // =================================================================================================================
    // Claim housekeeping
    // =================================================================================================================

    private async Task ReleaseClaimAsync(StudioBooking row)
    {
        if (_db.Entry(row).State == EntityState.Detached) return;
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCancelClaimAsync(StudioCancelClaim claim)
    {
        if (_db.Entry(claim).State != EntityState.Detached) _db.StudioCancelClaims.Remove(claim);
        else _db.StudioCancelClaims.Attach(claim).State = EntityState.Deleted;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>A cancelled booking no longer holds its slot: clear it (and its cancel claim) so the shopper can book again.</summary>
    private async Task RemoveBookingRowsAsync(StudioBooking row, CancellationToken ct)
    {
        var claim = await _db.StudioCancelClaims.FirstOrDefaultAsync(c => c.BookingKey == row.BookingKey, ct);
        if (claim is not null) _db.StudioCancelClaims.Remove(claim);
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(ct);
    }
}
