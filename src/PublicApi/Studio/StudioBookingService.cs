using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Books and cancels. Every write follows: claim (insert of the primary key) -> Mindbody call ->
/// record the result on the claim. A repeat of the same request waits for the first and gets its answer.
/// </summary>
public class StudioBookingService
{
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _mb;
    private readonly StudioLookups _lookups;
    private readonly StudioClientService _clients;
    private readonly StudioCatalogService _catalog;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway mb,
        StudioLookups lookups, StudioClientService clients, StudioCatalogService catalog, TimeProvider time,
        ILogger<StudioBookingService> logger)
    {
        _db = db;
        _users = users;
        _mb = mb;
        _lookups = lookups;
        _clients = clients;
        _catalog = catalog;
        _time = time;
        _logger = logger;
    }

    // ---- book a class ---------------------------------------------------------------------

    public async Task<BookingResponse> BookClassAsync(string userName, ClassBookingRequest req, CancellationToken ct)
    {
        if (req.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
        var client = await _clients.EnsureAsync(userName, req, ct);
        return await BookClassCoreAsync(userName, client, req.ClassId, shopperView: true, ct);
    }

    public async Task<BookingResponse> AdminBookClassAsync(AdminClassBookingRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
        if (req.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
        var user = await _users.FindByNameAsync(req.Shopper);
        if (user == null) throw StudioException.NotFound("That shopper does not exist.");
        var shopper = user.UserName ?? req.Shopper;

        var client = await _clients.FindReadyAsync(shopper, ct);
        if (client == null)
        {
            var hasDetails = !string.IsNullOrWhiteSpace(req.FirstName) || !string.IsNullOrWhiteSpace(req.LastName);
            if (!hasDetails)
                throw StudioException.Unprocessable("no_studio_client",
                    "That shopper is not a studio client yet; give their client details (firstName, lastName, homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone, referredBy) or let them book once.");
            client = await _clients.EnsureAsync(shopper, req, ct);
        }
        return await BookClassCoreAsync(shopper, client, req.ClassId, shopperView: false, ct);
    }

    private async Task<BookingResponse> BookClassCoreAsync(string userName, StudioClient client, int classId, bool shopperView, CancellationToken ct)
    {
        var zone = await _lookups.GetZoneAsync(ct);
        var cls = await _catalog.FindClassAsync(classId, shopperView, shopperView ? client.MindbodyClientId : null, zone, ct);
        if (cls == null) throw StudioException.NotFound("That class is not in the timetable.");
        var nowWall = StudioTime.ToWallClock(_time.GetUtcNow(), zone);
        var dto = StudioCatalogService.ToDto(cls, zone) ?? throw new StudioException(503, "upstream_format", "The studio sent a class without times.");
        if (shopperView)
        {
            if (!StudioCatalogService.IsAttendable(cls, nowWall, viewerKnown: true, out var why)) throw StudioException.Conflict("class_unavailable", why);
        }
        else
        {
            // an operator may place a shopper in any class of the timetable that is still on and has room
            if (cls.IsCanceled == true) throw StudioException.Conflict("class_unavailable", "This class has been cancelled.");
            if (cls.MaxCapacity.HasValue && cls.TotalBooked.HasValue && cls.TotalBooked >= cls.MaxCapacity)
                throw StudioException.Conflict("class_unavailable", "This class is full.");
        }

        var key = $"class|{StudioStore.Normalize(userName)}|{classId}";
        var fresh = NewBooking(key, StudioBooking.ClassKind, userName, client.MindbodyClientId!);
        fresh.ClassId = classId;
        fresh.LocationId = dto.LocationId;
        fresh.Name = dto.Name;
        fresh.StaffName = dto.Trainer;
        SetTimes(fresh, dto.StartTime, dto.EndTime);

        var (row, mine) = await AcquireAsync(fresh, ct);               // the claim write
        if (!mine) return ToResponse(row);

        try
        {
            var resp = await _mb.WriteAsync((tok, o, c) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                Body = new AddClientToClassRequest { ClientId = row.MindbodyClientId, ClassId = classId },
            }, o, c), ct);                                              // the SDK call
            var visit = resp.Visit;
            if (visit?.Id == null || visit.WaitlistEntryId != null)
                throw StudioException.Conflict("class_unavailable", "This class is full.");
            await RecordBookedAsync(row, visit.Id.Value);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            // refused, or the answer was lost: look at what the studio holds before reporting anything
            if (await SettleBookingAsync(row))
                return ToResponse(row);
            if (ex is StudioUnknownOutcomeException || ex is OperationCanceledException)
            {
                await ReleaseAsync(row);
                throw new StudioException(503, "outcome_unknown", "The studio did not confirm the booking; please check your bookings before trying again.", ex);
            }
            await ReleaseAsync(row);
            throw;
        }
        return ToResponse(row);
    }

    // ---- book an appointment --------------------------------------------------------------

    public async Task<BookingResponse> BookAppointmentAsync(string userName, AppointmentBookingRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (req.LocationId <= 0) throw StudioException.BadRequest("'locationId' is required.");
        if (req.StartTime == default) throw StudioException.BadRequest("'startTime' is required (ISO-8601 with offset).");

        var client = await _clients.EnsureAsync(userName, req, ct);
        var zone = await _lookups.GetZoneAsync(ct);

        var type = (await _lookups.GetSessionTypesAsync(ct)).FirstOrDefault(t => t.Id == req.SessionTypeId)
                   ?? throw StudioException.NotFound("That session type is not offered.");
        if (type.ResourceRequired == true)
            throw StudioException.Unprocessable("resource_required", "That session type needs a room or resource, which cannot be booked here.");
        if (!(await _lookups.GetLocationsAsync(ct)).Any(l => l.Id == req.LocationId))
            throw StudioException.Unprocessable("unknown_location", "locationId is not one of the studio's locations.");

        var startWall = StudioTime.ToWallClock(req.StartTime, zone);
        if (startWall <= StudioTime.ToWallClock(_time.GetUtcNow(), zone))
            throw StudioException.Unprocessable("in_the_past", "That time has already passed.");

        var grid = await _catalog.GetStartTimesAsync(req.SessionTypeId, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(startWall)))
            throw StudioException.Conflict("not_a_start_time", "A session of this type cannot start at that time.");

        var availability = await _catalog.GetAvailabilityAsync(req.SessionTypeId, req.LocationId, req.StaffId, DateOnly.FromDateTime(startWall), ct);
        var slot = availability.FirstOrDefault(a => a.Staff?.Id != null
            && a.StartDateTime is { } s && a.BookableEndDateTime is { } e
            && s.DateTime <= startWall && startWall <= e.DateTime);
        if (slot == null)
            throw StudioException.Conflict("no_trainer_free", "No trainer is free at that time.");

        var minutes = StudioCatalogService.SessionMinutes(type);
        var endWall = startWall.AddMinutes(minutes);
        var start = StudioTime.FromWallClock(startWall, zone) ?? throw StudioException.Unprocessable("invalid_time", "That time does not exist.");
        var end = StudioTime.FromWallClock(endWall, zone) ?? start.AddMinutes(minutes);

        var key = $"appt|{StudioStore.Normalize(userName)}|{req.SessionTypeId}|{req.LocationId}|{startWall.Ticks}";
        var fresh = NewBooking(key, StudioBooking.AppointmentKind, userName, client.MindbodyClientId!);
        fresh.SessionTypeId = req.SessionTypeId;
        fresh.LocationId = req.LocationId;
        fresh.StaffId = slot.Staff!.Id;
        fresh.StaffName = slot.Staff.DisplayName ?? slot.Staff.Name ?? $"{slot.Staff.FirstName} {slot.Staff.LastName}".Trim();
        fresh.Name = type.Name;
        SetTimes(fresh, start, end);
        fresh.StartLocal = startWall.ToString("s", CultureInfo.InvariantCulture);
        fresh.EndLocal = endWall.ToString("s", CultureInfo.InvariantCulture);

        var (row, mine) = await AcquireAsync(fresh, ct);               // the claim write
        if (!mine) return ToResponse(row);

        try
        {
            var resp = await _mb.WriteAsync((tok, o, c) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                Body = new AddAppointmentRequest
                {
                    ClientId = row.MindbodyClientId,
                    LocationId = req.LocationId,
                    SessionTypeId = req.SessionTypeId,
                    StaffId = row.StaffId,
                    StartDateTime = StudioTime.WallClockForWire(startWall),
                    EndDateTime = StudioTime.WallClockForWire(endWall),
                    PartnerExternalId = row.Reference.ToString("N"),
                },
            }, o, c), ct);                                              // the SDK call
            var id = resp.Appointment?.Id ?? throw new StudioException(503, "upstream_unavailable", "The studio did not confirm the booking.");
            await RecordBookedAsync(row, id);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            if (await SettleBookingAsync(row))
                return ToResponse(row);
            await ReleaseAsync(row);
            if (ex is StudioUnknownOutcomeException || ex is OperationCanceledException)
                throw new StudioException(503, "outcome_unknown", "The studio did not confirm the booking; please check your bookings before trying again.", ex);
            throw;
        }
        return ToResponse(row);
    }

    // ---- cancel ---------------------------------------------------------------------------

    public Task<CancelResponse> CancelClassAsync(string userName, long bookingId, CancellationToken ct)
        => CancelAsync(userName, StudioBooking.ClassKind, bookingId, ct);

    public Task<CancelResponse> CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct)
        => CancelAsync(userName, StudioBooking.AppointmentKind, bookingId, ct);

    private async Task<CancelResponse> CancelAsync(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var user = StudioStore.Normalize(userName);
        while (true)
        {
            // only a booking this app made for this caller can be cancelled by them
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
                b.UserName == user && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);
            if (row == null) throw StudioException.NotFound("No such booking.");

            switch (row.Status)
            {
                case StudioBooking.Cancelled:
                    return new CancelResponse { BookingId = bookingId };   // a repeat of a cancel is still a success
                case StudioBooking.Pending:
                case StudioBooking.Cancelling:
                    if (IsStale(row))
                    {
                        if (!await SettleBookingAsync(row)) await SetStatusAsync(row, StudioBooking.Cancelled);
                        _db.ChangeTracker.Clear();
                        continue;
                    }
                    await WaitAsync(ct);
                    _db.ChangeTracker.Clear();
                    continue;
            }

            // Booked: take the cancel claim
            row.Status = StudioBooking.Cancelling;
            row.Generation++;
            row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            try { await _db.SaveChangesAsync(ct); }   // the claim write
            catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); continue; }

            try
            {
                if (kind == StudioBooking.ClassKind)
                    await _mb.WriteAsync((tok, o, c) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = tok,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = row.ClassId!.Value,
                            ClientId = row.MindbodyClientId,
                            VisitId = (int)bookingId,
                        },
                    }, o, c), ct);                                     // the SDK call
                else
                    await _mb.WriteAsync((tok, o, c) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = tok,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, o, c), ct);
                await SetStatusAsync(row, StudioBooking.Cancelled);
                return new CancelResponse { BookingId = bookingId };
            }
            catch (Exception ex) when (ex is StudioException or OperationCanceledException)
            {
                // is it cancelled anyway? (a lost answer, or already cancelled at the studio)
                var stillBooked = await SettleBookingAsync(row);
                if (!stillBooked)
                {
                    await SetStatusAsync(row, StudioBooking.Cancelled);
                    return new CancelResponse { BookingId = bookingId };
                }
                await SetStatusAsync(row, StudioBooking.Booked);
                if (ex is StudioUnknownOutcomeException || ex is OperationCanceledException)
                    throw new StudioException(503, "outcome_unknown", "The studio did not confirm the cancellation; try again.", ex);
                throw;
            }
        }
    }

    // ---- claim helpers --------------------------------------------------------------------

    private StudioBooking NewBooking(string key, string kind, string userName, string clientId)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        return new StudioBooking
        {
            BookingKey = key,
            Kind = kind,
            UserName = StudioStore.Normalize(userName),
            MindbodyClientId = clientId,
            Status = StudioBooking.Pending,
            Reference = Guid.NewGuid(),
            CreatedUtc = now,
            UpdatedUtc = now,
        };
    }

    private static void SetTimes(StudioBooking b, DateTimeOffset start, DateTimeOffset end)
    {
        b.StartTime = start.ToString("o", CultureInfo.InvariantCulture);
        b.EndTime = end.ToString("o", CultureInfo.InvariantCulture);
        b.StartLocal = start.DateTime.ToString("s", CultureInfo.InvariantCulture);
        b.EndLocal = end.DateTime.ToString("s", CultureInfo.InvariantCulture);
    }

    private bool IsStale(StudioBooking b) => _time.GetUtcNow().UtcDateTime - b.UpdatedUtc > StudioStore.StaleAfter;

    private static async Task WaitAsync(CancellationToken ct)
    {
        try { await Task.Delay(StudioStore.PollInterval, ct); }
        catch (OperationCanceledException)
        {
            throw StudioException.Conflict("in_progress", "That request is still being processed; try again shortly.");
        }
    }

    /// <summary>Insert the claim, or answer from the claim already there. Mine = this request owns the Mindbody call.</summary>
    private async Task<(StudioBooking Row, bool Mine)> AcquireAsync(StudioBooking fresh, CancellationToken ct)
    {
        while (true)
        {
            _db.StudioBookings.Add(fresh);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (fresh, true);
            }
            catch (Exception ex) when (StudioStore.IsDuplicate(ex))
            {
                _db.ChangeTracker.Clear();
            }

            var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == fresh.BookingKey, ct);
            if (existing == null) continue;   // released meanwhile

            switch (existing.Status)
            {
                case StudioBooking.Booked:
                    return (existing, false);

                case StudioBooking.Cancelled:
                    // booking again after a cancel: flip the same row back to pending; the generation lets one caller win
                    existing.Status = StudioBooking.Pending;
                    existing.Generation++;
                    existing.Reference = fresh.Reference;
                    existing.MindbodyClientId = fresh.MindbodyClientId;
                    existing.MindbodyBookingId = null;
                    existing.StaffId = fresh.StaffId;
                    existing.StaffName = fresh.StaffName;
                    existing.Name = fresh.Name;
                    existing.StartTime = fresh.StartTime;
                    existing.EndTime = fresh.EndTime;
                    existing.StartLocal = fresh.StartLocal;
                    existing.EndLocal = fresh.EndLocal;
                    existing.UpdatedUtc = fresh.UpdatedUtc;
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                        return (existing, true);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.ChangeTracker.Clear();
                        continue;
                    }

                default:   // Pending or Cancelling, held by another request
                    if (IsStale(existing))
                    {
                        _logger.LogWarning("Settling a stale booking claim");
                        if (!await SettleBookingAsync(existing)) await SetStatusAsync(existing, StudioBooking.Cancelled);
                        _db.ChangeTracker.Clear();
                        continue;
                    }
                    _db.ChangeTracker.Clear();
                    await WaitAsync(ct);
                    continue;
            }
        }
    }

    private async Task RecordBookedAsync(StudioBooking row, long mindbodyId)
    {
        row.MindbodyBookingId = mindbodyId;
        row.Status = StudioBooking.Booked;
        row.Generation++;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SetStatusAsync(StudioBooking row, string status)
    {
        row.Status = status;
        row.Generation++;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); }
    }

    /// <summary>The claim goes back so a retry can try again: a flipped row becomes Cancelled, a first claim is deleted.</summary>
    private async Task ReleaseAsync(StudioBooking row)
    {
        try
        {
            if (row.Generation == 0 && row.MindbodyBookingId == null && row.Status == StudioBooking.Pending)
            {
                _db.StudioBookings.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            else
            {
                row.MindbodyBookingId = null;
                await SetStatusAsync(row, StudioBooking.Cancelled);
            }
        }
        catch (Exception ex) when (ex is DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Re-reads Mindbody to find out whether the booking exists. True = the booking exists
    /// (the row is recorded as Booked); false = it does not. Throws only if the re-read itself fails
    /// and then leaves the claim as it is.
    /// </summary>
    private async Task<bool> SettleBookingAsync(StudioBooking row)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cts.Token;
        try
        {
            long? found = null;
            if (row.Kind == StudioBooking.ClassKind)
            {
                var r = await _mb.ReadAsync((tok, o, c) => _mb.Client.ClassApi.GetClassVisits(new GetClassVisitsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    RequestClassId = row.ClassId!.Value,
                }, o, c), ct);
                found = r.Class?.Visits?.FirstOrDefault(v => v.ClientId == row.MindbodyClientId
                    && v.LateCancelled != true)?.Id;
            }
            else
            {
                var day = DateTime.Parse(row.StartLocal, CultureInfo.InvariantCulture);
                var r = await _mb.ReadAsync((tok, o, c) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    RequestClientId = row.MindbodyClientId,
                    RequestStartDate = StudioTime.DateFilter(DateOnly.FromDateTime(day)),
                    RequestEndDate = StudioTime.DateFilter(DateOnly.FromDateTime(day)),
                }, o, c), ct);
                var mine = r.Appointments?.FirstOrDefault(a => row.MindbodyBookingId != null
                    ? a.Id == row.MindbodyBookingId
                    : a.PartnerExternalId == row.Reference.ToString("N"));
                if (mine?.Id != null && mine.Status != Status.Cancelled && mine.Status != Status.LateCancelled) found = mine.Id;
            }

            if (found == null) return false;
            if (row.Status != StudioBooking.Booked || row.MindbodyBookingId != found)
                await RecordBookedAsync(row, found.Value);
            return true;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            // could not settle: leave the claim as it is (a later request settles it when it goes stale)
            _logger.LogError("Could not re-read the studio to settle a booking outcome");
            throw new StudioException(503, "outcome_unknown", "The studio did not confirm the outcome; please check your bookings before trying again.", ex);
        }
    }

    private static BookingResponse ToResponse(StudioBooking b) => new()
    {
        BookingId = b.MindbodyBookingId ?? 0,
        Kind = b.Kind,
        ClassId = b.ClassId,
        SessionTypeId = b.SessionTypeId,
        LocationId = b.LocationId,
        Name = b.Name,
        TrainerId = b.StaffId,
        Trainer = b.StaffName,
        StartTime = DateTimeOffset.Parse(b.StartTime, CultureInfo.InvariantCulture),
        EndTime = DateTimeOffset.Parse(b.EndTime, CultureInfo.InvariantCulture),
        Status = "booked",
    };
}
