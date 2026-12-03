using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed class StudioService
{
    private const int DEFAULT_RANGE_DAYS = 7;
    private const int MAX_CLASS_RANGE_DAYS = 92;
    private const int MAX_SLOT_RANGE_DAYS = 366;
    private const int MAX_TRAINER_TRIES = 6;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SettleWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Mindbody reports class times as the studio's wall-clock time (the SDK reads a value without an offset as UTC,
    /// so the digits are the site's local time). Kept in one place so a correction is one line.
    /// </summary>
    private const bool CLASS_TIMES_ARE_SITE_LOCAL = true;

    private readonly MindbodyGateway _mb;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, SiteClock clock, CatalogContext db, ILogger<StudioService> logger)
    {
        _mb = mb;
        _clock = clock;
        _db = db;
        _logger = logger;
    }

    // =========================================================================================
    // 1. Classes
    // =========================================================================================

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (from is not null && to is not null && to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? start.AddDays(DEFAULT_RANGE_DAYS);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MAX_CLASS_RANGE_DAYS)
            throw new StudioException(400, $"The range can span at most {MAX_CLASS_RANGE_DAYS} days.");

        var (classes, truncated) = await _mb.GetClassesAsync(
            Midnight(start.AddDays(-1), zone), Midnight(end.AddDays(1), zone), shopperView: true, null, ct);

        var now = _clock.UtcNow;
        var result = new StudioClassListResponse { Truncated = truncated };
        foreach (var c in classes)
        {
            if (!TryTimes(c, zone, out var s, out var e)) continue;
            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end) continue;
            if (!IsBookableByShopper(c, s, now)) continue;
            result.Classes.Add(ToDto(c, s, e));
        }
        result.Classes = result.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return result;
    }

    private static bool IsBookableByShopper(Class c, DateTimeOffset start, DateTimeOffset now) =>
        c.Id is not null &&
        c.IsCanceled != true &&
        c.Active != false &&
        start > now &&
        !IsFull(c);

    private static bool IsFull(Class c)
    {
        if (c.MaxCapacity is not null && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity) return true;
        if (c.WebCapacity is not null && c.WebBooked is not null && c.WebBooked >= c.WebCapacity) return true;
        return false;
    }

    private static bool TryTimes(Class c, TimeZoneInfo zone, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (c.StartDateTime is null || c.EndDateTime is null) return false;
        start = ClassInstant(c.StartDateTime.Value, zone);
        end = ClassInstant(c.EndDateTime.Value, zone);
        return true;
    }

    private static DateTimeOffset ClassInstant(DateTimeOffset value, TimeZoneInfo zone) =>
        CLASS_TIMES_ARE_SITE_LOCAL
            ? SiteClock.FromWallClock(value.DateTime, zone)
            : SiteClock.FromInstant(value, zone);

    private static StudioClassDto ToDto(Class c, DateTimeOffset s, DateTimeOffset e)
    {
        int? spots = null;
        if (c.MaxCapacity is not null && c.TotalBooked is not null) spots = Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value);
        return new StudioClassDto
        {
            Id = c.Id!.Value,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = s,
            EndTime = e,
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            TrainerName = c.Staff?.DisplayName ?? c.Staff?.Name,
            SpotsLeft = spots,
        };
    }

    // =========================================================================================
    // 2. Session times
    // =========================================================================================

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber >= MAX_SLOT_RANGE_DAYS)
            throw new StudioException(400, $"The range can span at most {MAX_SLOT_RANGE_DAYS} days.");

        var sessionType = await FindAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var times = (await _mb.GetActiveSessionTimesAsync(sessionTypeId.Value, ct)).Select(ParseTimeOfDay).Distinct().OrderBy(t => t).ToList();
        var minutes = sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60;

        var result = new StudioSlotListResponse { SessionTypeId = sessionTypeId.Value, SessionTypeName = sessionType.Name };
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(t);
                result.Slots.Add(new StudioSlotDto
                {
                    StartTime = SiteClock.FromWallClock(wall, zone),
                    EndTime = SiteClock.FromWallClock(wall.AddMinutes(minutes), zone),
                });
            }
        }
        return result;
    }

    private async Task<SessionType> FindAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        var st = types.FirstOrDefault(t => t.Id == id);
        if (st is null || !string.Equals(st.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase))
            throw new StudioException(404, $"There is no bookable session type {id}.");
        return st;
    }

    private TimeOnly ParseTimeOfDay(string raw)
    {
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return TimeOnly.FromDateTime(dto.DateTime);
        if (TimeOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        _logger.LogError("Unreadable session time from the studio system: {Raw}", raw);
        throw new StudioException(502, "The studio system returned a session time that could not be read.");
    }

    // =========================================================================================
    // 3. Book
    // =========================================================================================

    public async Task<StudioBookingResponse> BookClassAsync(string identity, BookClassRequest request, CancellationToken ct)
    {
        if (request.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
        var classId = request.ClassId.Value;
        var ownerKey = OwnerKey(identity);

        // A repeat of a booking that already went through answers the same success.
        var knownClient = await LinkedClientIdAsync(ownerKey, ct);
        if (knownClient is not null)
        {
            var existing = await SettledAsync(ClassKey(knownClient, classId), ct);
            if (existing is { State: StudioBooking.BOOKED }) return ToResponse(existing);
        }

        var zone = await _clock.GetZoneAsync(ct);
        var (cls, start, end) = await FindClassAsync(classId, zone, ct);
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        if (start <= _clock.UtcNow) throw new StudioException(409, "That class has already started.");
        if (IsFull(cls)) throw new StudioException(409, "That class is full.");

        var clientId = knownClient ?? await EnsureClientAsync(identity, request, ct);
        return await BookClassForClientAsync(ownerKey, clientId, cls, start, end, ct);
    }

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' is required.");
        if (request.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
        var ownerKey = OwnerKey(request.Shopper);
        var clientId = await LinkedClientIdAsync(ownerKey, ct)
            ?? throw new StudioException(404, "That shopper has no studio client profile yet; they create one with their first booking.");

        var existing = await SettledAsync(ClassKey(clientId, request.ClassId.Value), ct);
        if (existing is { State: StudioBooking.BOOKED }) return ToResponse(existing);

        var zone = await _clock.GetZoneAsync(ct);
        var (cls, start, end) = await FindClassAsync(request.ClassId.Value, zone, ct, shopperView: false);
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        return await BookClassForClientAsync(ownerKey, clientId, cls, start, end, ct);
    }

    private async Task<(Class Class, DateTimeOffset Start, DateTimeOffset End)> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct, bool shopperView = true)
    {
        var today = await _clock.TodayAsync(ct);
        var (classes, _) = await _mb.GetClassesAsync(
            Midnight(today.AddDays(-1), zone), Midnight(today.AddDays(MAX_CLASS_RANGE_DAYS * 2), zone), shopperView, new[] { classId }, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null || !TryTimes(cls, zone, out var s, out var e))
            throw new StudioException(404, $"There is no class {classId} to book.");
        return (cls, s, e);
    }

    private async Task<StudioBookingResponse> BookClassForClientAsync(string ownerKey, string clientId, Class cls, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var candidate = new StudioBooking
        {
            BookingKey = ClassKey(clientId, classId),
            Kind = StudioBooking.KIND_CLASS,
            OwnerKey = ownerKey,
            MindbodyClientId = clientId,
            ClassId = classId,
            LocationId = cls.Location?.Id,
            StaffId = cls.Staff?.Id,
            StartTime = start,
            EndTime = end,
        };

        var claim = await ClaimAsync(candidate, ct);
        if (claim.Settled is not null) return ToResponse(claim.Settled);
        var row = claim.Row!;

        // A claim left by a request that died part-way: find out whether Mindbody already has the booking.
        if (claim.Stale && await ReconcileClassVisitAsync(row, start, ct)) return ToResponse(row);

        try
        {
            var visit = await _mb.AddClientToClassAsync(clientId, classId, ct);
            if (visit.Id is null)
            {
                await ReleaseAsync(row);
                throw new StudioException(409, "That class is full.");
            }
            row.MindbodyId = visit.Id;
            row.State = StudioBooking.BOOKED;
            await SaveAsync(row, ct);
            _logger.LogInformation("Class {ClassId} booked, visit {VisitId}", classId, visit.Id);
            return ToResponse(row);
        }
        catch (StudioConnectionException)
        {
            // No answer: the booking may have landed. Settle it here instead of reporting a failure.
            if (await TryReconcileAsync(() => ReconcileClassVisitAsync(row, start, ct))) return ToResponse(row);
            await ReleaseAsync(row);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<bool> ReconcileClassVisitAsync(StudioBooking row, DateTimeOffset start, CancellationToken ct)
    {
        var visits = await _mb.GetClientVisitsAsync(row.MindbodyClientId, start.AddDays(-1), start.AddDays(1), ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true && v.Id is not null);
        if (visit is null) return false;
        row.MindbodyId = visit.Id;
        row.State = StudioBooking.BOOKED;
        await SaveAsync(row, ct);
        return true;
    }

    public async Task<StudioBookingResponse> BookAppointmentAsync(string identity, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (request.StartTime is null) throw new StudioException(400, "'startTime' is required.");
        var sessionTypeId = request.SessionTypeId.Value;
        var zone = await _clock.GetZoneAsync(ct);
        var wall = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(request.StartTime.Value, zone).DateTime, DateTimeKind.Unspecified);
        var ownerKey = OwnerKey(identity);
        var natural = $"{sessionTypeId}:{wall:yyyyMMddHHmm}";

        var knownClient = await LinkedClientIdAsync(ownerKey, ct);
        if (knownClient is not null)
        {
            var existing = await SettledAsync(AppointmentKey(knownClient, natural), ct);
            if (existing is { State: StudioBooking.BOOKED }) return ToResponse(existing);
        }

        if (SiteClock.FromWallClock(wall, zone) <= _clock.UtcNow) throw new StudioException(409, "That time has already passed.");
        await FindAppointmentSessionTypeAsync(sessionTypeId, ct);

        var items = await _mb.GetBookableItemsAsync(sessionTypeId, SiteClock.FromWallClock(wall.Date, zone), request.StaffId, request.LocationId, ct);
        var candidates = items
            .Where(a => a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null)
            .Where(a => a.StartDateTime!.Value.DateTime <= wall && wall <= LastStart(a))
            .OrderBy(a => a.StartDateTime!.Value.DateTime == wall ? 0 : 1)
            .ThenBy(a => a.Staff!.Id)
            .Take(MAX_TRAINER_TRIES)
            .ToList();
        if (candidates.Count == 0) throw new StudioException(409, "No trainer is free for that session at that time.");
        var match = candidates[0];

        var clientId = knownClient ?? await EnsureClientAsync(identity, request, ct);
        var staffId = match.Staff!.Id!.Value;
        var locationId = match.Location!.Id!.Value;

        var candidate = new StudioBooking
        {
            BookingKey = AppointmentKey(clientId, natural),
            Kind = StudioBooking.KIND_APPOINTMENT,
            OwnerKey = ownerKey,
            MindbodyClientId = clientId,
            SessionTypeId = sessionTypeId,
            StaffId = staffId,
            LocationId = locationId,
            StartTime = SiteClock.FromWallClock(wall, zone),
        };
        var claim = await ClaimAsync(candidate, ct);
        if (claim.Settled is not null) return ToResponse(claim.Settled);
        var row = claim.Row!;

        if (claim.Stale && await ReconcileAppointmentAsync(row, wall, zone, ct)) return ToResponse(row);

        try
        {
            Appointment? appt = null;
            StudioException? refusal = null;
            foreach (var a in candidates)
            {
                try
                {
                    // The availability list is a hint; the studio system has the last word. A refusal moves on to the next trainer.
                    appt = await _mb.AddAppointmentAsync(new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = a.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = a.Staff!.Id!.Value,
                        StartDateTime = SiteClock.FromWallClock(wall, zone),
                        ApplyPayment = false,
                    }, ct);
                    row.StaffId = a.Staff.Id;
                    row.LocationId = a.Location.Id;
                    break;
                }
                catch (StudioException ex) when (ex is not StudioConnectionException && ex.StatusCode == 422)
                {
                    refusal = ex;
                }
            }
            if (appt is null) throw refusal ?? new StudioException(409, "No trainer is free for that session at that time.");
            if (appt.Id is null)
            {
                await ReleaseAsync(row);
                throw new StudioException(502, "The studio system did not confirm the booking.");
            }
            row.MindbodyId = appt.Id;
            if (appt.EndDateTime is not null) row.EndTime = SiteClock.FromWallClock(appt.EndDateTime.Value.DateTime, zone);
            row.State = StudioBooking.BOOKED;
            await SaveAsync(row, ct);
            _logger.LogInformation("Appointment booked, id {AppointmentId}", appt.Id);
            return ToResponse(row);
        }
        catch (StudioConnectionException)
        {
            if (await TryReconcileAsync(() => ReconcileAppointmentAsync(row, wall, zone, ct))) return ToResponse(row);
            await ReleaseAsync(row);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private static DateTime LastStart(Availability a) =>
        (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime)!.Value.DateTime;

    private async Task<bool> ReconcileAppointmentAsync(StudioBooking row, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        var appts = await _mb.GetClientAppointmentsAsync(row.MindbodyClientId, SiteClock.FromWallClock(wall.Date, zone), SiteClock.FromWallClock(wall.Date.AddDays(1), zone), ct);
        var appt = appts.FirstOrDefault(a =>
            a.SessionTypeId == row.SessionTypeId &&
            a.StartDateTime is not null && a.StartDateTime.Value.DateTime == wall &&
            a.Id is not null &&
            !IsCancelledStatus(a.Status?.ToString()));
        if (appt is null) return false;
        row.MindbodyId = appt.Id;
        if (appt.EndDateTime is not null) row.EndTime = SiteClock.FromWallClock(appt.EndDateTime.Value.DateTime, zone);
        row.State = StudioBooking.BOOKED;
        await SaveAsync(row, ct);
        return true;
    }

    private static bool IsCancelledStatus(string? status) =>
        status is not null && status.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    /// <summary>Runs a reconcile read; a failure of the read itself leaves the outcome unknown (false).</summary>
    private async Task<bool> TryReconcileAsync(Func<Task<bool>> reconcile)
    {
        try { return await reconcile(); }
        catch (Exception ex) when (ex is StudioException)
        {
            _logger.LogWarning("Could not settle an unknown studio write: {Message}", ex.Message);
            return false;
        }
    }

    // =========================================================================================
    // 4. Cancel
    // =========================================================================================

    public Task<StudioBookingResponse> CancelClassBookingAsync(string identity, long bookingId, CancellationToken ct) =>
        CancelAsync(identity, bookingId, StudioBooking.KIND_CLASS, ct);

    public Task<StudioBookingResponse> CancelAppointmentBookingAsync(string identity, long bookingId, CancellationToken ct) =>
        CancelAsync(identity, bookingId, StudioBooking.KIND_APPOINTMENT, ct);

    private async Task<StudioBookingResponse> CancelAsync(string identity, long bookingId, string kind, CancellationToken ct)
    {
        var ownerKey = OwnerKey(identity);
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.OwnerKey == ownerKey && b.Kind == kind && b.MindbodyId == bookingId, ct)
            ?? throw new StudioException(404, $"You have no {kind} booking {bookingId}.");

        if (row.State == StudioBooking.CANCELLED) return ToResponse(row);

        if (row.State == StudioBooking.CANCELLING && DateTime.UtcNow - row.UpdatedUtc < StaleClaim)
        {
            // Another request (usually the app's own earlier try) is cancelling it right now.
            var settled = await SettledAsync(row.BookingKey, ct);
            if (settled is { State: StudioBooking.CANCELLED }) return ToResponse(settled);
            throw new StudioException(409, "That booking is being cancelled; try again in a moment.");
        }
        if (row.State is not (StudioBooking.BOOKED or StudioBooking.CANCELLING))
            throw new StudioException(409, "That booking cannot be cancelled right now.");

        var previous = row.State;
        row.State = StudioBooking.CANCELLING;
        row.ClaimToken = Guid.NewGuid();
        row.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(row).State = EntityState.Detached;
            var latest = await SettledAsync(row.BookingKey, ct);
            if (latest is { State: StudioBooking.CANCELLED }) return ToResponse(latest);
            throw new StudioException(409, "That booking is being cancelled; try again in a moment.");
        }

        try
        {
            if (kind == StudioBooking.KIND_CLASS)
                await _mb.RemoveClientFromClassAsync(row.MindbodyClientId, row.ClassId!.Value, row.MindbodyId, ct);
            else
                await _mb.CancelAppointmentAsync(row.MindbodyId!.Value, ct);
        }
        catch (StudioConnectionException)
        {
            if (await TryReconcileAsync(() => IsGoneAsync(row, kind, ct)))
            {
                await MarkCancelledAsync(row, ct);
                return ToResponse(row);
            }
            // Unknown: the row stays "Cancelling"; the app's next try settles it the same way.
            throw;
        }
        catch (StudioException)
        {
            row.State = previous;
            row.ClaimToken = Guid.NewGuid();
            await SaveBestEffortAsync(row);
            throw;
        }

        await MarkCancelledAsync(row, ct);
        _logger.LogInformation("Booking {BookingId} ({Kind}) cancelled", bookingId, kind);
        return ToResponse(row);
    }

    private async Task<bool> IsGoneAsync(StudioBooking row, string kind, CancellationToken ct)
    {
        var day = row.StartTime ?? DateTimeOffset.UtcNow;
        if (kind == StudioBooking.KIND_CLASS)
        {
            var visits = await _mb.GetClientVisitsAsync(row.MindbodyClientId, day.AddDays(-1), day.AddDays(1), ct);
            return !visits.Any(v => v.Id == row.MindbodyId && v.LateCancelled != true);
        }
        var appts = await _mb.GetClientAppointmentsAsync(row.MindbodyClientId, day.AddDays(-1), day.AddDays(1), ct);
        var appt = appts.FirstOrDefault(a => a.Id == row.MindbodyId);
        return appt is null || IsCancelledStatus(appt.Status?.ToString());
    }

    private async Task MarkCancelledAsync(StudioBooking row, CancellationToken ct)
    {
        row.State = StudioBooking.CANCELLED;
        row.ClaimToken = Guid.NewGuid();
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    // =========================================================================================
    // 5. Trainers
    // =========================================================================================

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated) = await _mb.GetStaffAsync(ct);
        var response = new StudioTrainerListResponse { Truncated = truncated };
        foreach (var s in staff.OrderBy(s => s.LastName).ThenBy(s => s.FirstName))
        {
            response.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id,
                FirstName = s.FirstName,
                LastName = s.LastName,
                Name = s.Name,
                DisplayName = s.DisplayName,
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
                IsMale = s.IsMale,
                Active = s.Active,
            });
        }
        // Without the viewing permission the studio system returns only names and bio.
        if (staff.Count > 0 && staff.All(s => s.Email is null && s.MobilePhone is null && s.HomePhone is null && s.WorkPhone is null && s.Address is null))
            response.ContactDetailsComplete = false;
        return response;
    }

    // =========================================================================================
    // Client identity
    // =========================================================================================

    private async Task<string?> LinkedClientIdAsync(string ownerKey, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityKey == ownerKey, ct);
        return link is { State: StudioClientLink.COMPLETE } ? link.MindbodyClientId : null;
    }

    /// <summary>Creates the studio client for this eShop identity, once. A concurrent or repeated first booking gets the same client.</summary>
    private async Task<string> EnsureClientAsync(string identity, StudioProfileInput p, CancellationToken ct)
    {
        var ownerKey = OwnerKey(identity);
        var (firstName, lastName) = Names(identity, p);
        var profile = ValidateProfile(identity, p);

        var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.IdentityKey == ownerKey, ct);
        if (link is { State: StudioClientLink.COMPLETE }) return link.MindbodyClientId!;

        if (link is null)
        {
            link = new StudioClientLink { IdentityKey = ownerKey };
            _db.StudioClientLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                // Someone else holds the claim (the primary key refused ours).
                _db.Entry(link).State = EntityState.Detached;
                return await WaitForClientAsync(ownerKey, ct);
            }
        }
        else if (DateTime.UtcNow - link.CreatedUtc < StaleClaim)
        {
            return await WaitForClientAsync(ownerKey, ct);
        }
        else
        {
            link.CreatedUtc = DateTime.UtcNow; // take over a claim whose owner died
            await _db.SaveChangesAsync(ct);
        }

        try
        {
            var locations = await _mb.GetLocationsAsync(ct);
            var location = locations.FirstOrDefault(l => l.Id == profile.HomeLocationId)
                ?? throw new StudioException(400, $"There is no studio location {profile.HomeLocationId}.");
            var referral = (await _mb.GetReferralTypesAsync(ct)).FirstOrDefault(r => string.Equals(r, profile.ReferralType, StringComparison.OrdinalIgnoreCase))
                ?? throw new StudioException(400, "'referralType' is not one of the studio's referral types.");

            var unsupported = (await _mb.GetRequiredClientFieldsAsync(ct)).Where(f => !KnownRequiredFields.Contains(f)).ToList();
            if (unsupported.Count > 0)
                throw new StudioException(422, $"The studio also requires: {string.Join(", ", unsupported)}.");

            string? clientId = await _mb.FindClientIdAsync(firstName, lastName, identity, ct);
            if (clientId is null)
            {
                try
                {
                    var created = await _mb.AddClientAsync(new AddClientRequest
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = identity,
                        AddressLine1 = profile.StreetAddress,
                        City = profile.City,
                        State = profile.State,
                        PostalCode = profile.PostalCode,
                        BirthDate = new DateTimeOffset(profile.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = profile.MobilePhone,
                        ReferredBy = referral,
                        HomeLocation = new Location { Id = location.Id },
                    }, ct);
                    clientId = created.Id ?? throw new StudioException(502, "The studio system did not return the new client.");
                    link.MindbodyUniqueId = created.UniqueId;
                }
                catch (StudioConnectionException)
                {
                    clientId = await FindClientIdSafelyAsync(firstName, lastName, identity, ct)
                        ?? throw new StudioException(503, "The studio system did not answer in time; please try again.");
                }
            }

            link.MindbodyClientId = clientId;
            link.State = StudioClientLink.COMPLETE;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Studio client linked for a shopper");
            return clientId;
        }
        catch (StudioException ex) when (ex is not StudioConnectionException || link.MindbodyClientId is null)
        {
            await ReleaseLinkAsync(link);
            throw;
        }
    }

    private async Task<string?> FindClientIdSafelyAsync(string firstName, string lastName, string email, CancellationToken ct)
    {
        try { return await _mb.FindClientIdAsync(firstName, lastName, email, ct); }
        catch (StudioException) { return null; }
    }

    private async Task<string> WaitForClientAsync(string ownerKey, CancellationToken ct)
    {
        var until = DateTime.UtcNow + SettleWait;
        while (DateTime.UtcNow < until)
        {
            var id = await LinkedClientIdAsync(ownerKey, ct);
            if (id is not null) return id;
            await Task.Delay(300, ct);
        }
        throw new StudioException(409, "Your studio profile is being created; please try again in a moment.");
    }

    private async Task ReleaseLinkAsync(StudioClientLink link)
    {
        try
        {
            _db.StudioClientLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release a studio profile claim");
            _db.Entry(link).State = EntityState.Detached;
        }
    }

    // Fields Mindbody may list as required that this app collects.
    private static readonly HashSet<string> KnownRequiredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
    };

    private sealed record Profile(int HomeLocationId, string StreetAddress, string City, string State, string PostalCode, DateOnly BirthDate, string MobilePhone, string ReferralType);

    private static Profile ValidateProfile(string identity, StudioProfileInput p)
    {
        var missing = new List<string>();
        void Need(bool ok, string name) { if (!ok) missing.Add(name); }
        Need(p.HomeLocationId is > 0, "homeLocationId");
        Need(!string.IsNullOrWhiteSpace(p.StreetAddress), "streetAddress");
        Need(!string.IsNullOrWhiteSpace(p.City), "city");
        Need(!string.IsNullOrWhiteSpace(p.State), "state");
        Need(!string.IsNullOrWhiteSpace(p.PostalCode), "postalCode");
        Need(!string.IsNullOrWhiteSpace(p.DateOfBirth), "dateOfBirth");
        Need(!string.IsNullOrWhiteSpace(p.MobilePhone), "mobilePhone");
        Need(!string.IsNullOrWhiteSpace(p.ReferralType), "referralType");
        if (missing.Count > 0)
            throw new StudioException(400, $"Your first booking needs these details for the studio: {string.Join(", ", missing)}.");

        if (!identity.Contains('@'))
            throw new StudioException(400, "Your account has no email address, which the studio needs.");

        DateOnly dob;
        if (DateOnly.TryParse(p.DateOfBirth, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) dob = d;
        else if (DateTimeOffset.TryParse(p.DateOfBirth, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) dob = DateOnly.FromDateTime(dto.DateTime);
        else throw new StudioException(400, "'dateOfBirth' must be a date such as 1990-04-23.");
        if (dob >= DateOnly.FromDateTime(DateTime.UtcNow) || dob.Year < 1900)
            throw new StudioException(400, "'dateOfBirth' is not a valid date of birth.");

        return new Profile(p.HomeLocationId!.Value, p.StreetAddress!.Trim(), p.City!.Trim(), p.State!.Trim(), p.PostalCode!.Trim(), dob, p.MobilePhone!.Trim(), p.ReferralType!.Trim());
    }

    /// <summary>First and last name for the studio. The eShop identity has none, so they come from the request, else from the email.</summary>
    private static (string First, string Last) Names(string identity, StudioProfileInput p)
    {
        var local = identity.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(p.FirstName) ? p.FirstName.Trim() : Cap(parts.Length > 0 ? parts[0] : "Shopper");
        var last = !string.IsNullOrWhiteSpace(p.LastName) ? p.LastName.Trim() : (parts.Length > 1 ? Cap(parts[^1]) : "Shopper");
        return (first, last);
    }

    // =========================================================================================
    // Booking claims
    // =========================================================================================

    private sealed record ClaimResult(StudioBooking? Row, StudioBooking? Settled, bool Stale);

    /// <summary>
    /// Claims the booking in the store before Mindbody is called. The primary key refuses a second claim,
    /// so two requests for the same booking never both reach Mindbody.
    /// </summary>
    private async Task<ClaimResult> ClaimAsync(StudioBooking candidate, CancellationToken ct)
    {
        // The primary key is the guard; looking first only spares the common repeat from a failed insert.
        if (!await _db.StudioBookings.AsNoTracking().AnyAsync(b => b.BookingKey == candidate.BookingKey, ct))
        {
            _db.StudioBookings.Add(candidate);
            try
            {
                await _db.SaveChangesAsync(ct);
                return new ClaimResult(candidate, null, false);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(candidate).State = EntityState.Detached; // a concurrent request claimed it first
            }
        }

        var existing = await SettledAsync(candidate.BookingKey, ct);
        if (existing is null) throw new StudioException(409, "That booking is being processed; please try again.");
        if (existing.State == StudioBooking.BOOKED) return new ClaimResult(null, existing, false);

        var stale = existing.State == StudioBooking.PENDING;
        if (existing.State is StudioBooking.PENDING or StudioBooking.CANCELLING)
        {
            if (DateTime.UtcNow - existing.UpdatedUtc < StaleClaim)
                throw new StudioException(409, "That booking is being processed; please try again in a moment.");
            if (existing.State == StudioBooking.CANCELLING)
                throw new StudioException(409, "That booking is being cancelled; please try again in a moment.");
        }

        // A cancelled (or abandoned) booking is claimed again, guarded by the claim token.
        var row = await _db.StudioBookings.FirstAsync(b => b.BookingKey == candidate.BookingKey, ct);
        row.State = StudioBooking.PENDING;
        row.ClaimToken = Guid.NewGuid();
        row.UpdatedUtc = DateTime.UtcNow;
        row.OwnerKey = candidate.OwnerKey;
        row.StartTime = candidate.StartTime;
        row.EndTime = candidate.EndTime;
        row.StaffId = candidate.StaffId;
        row.LocationId = candidate.LocationId;
        row.MindbodyId = stale ? row.MindbodyId : null;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(row).State = EntityState.Detached;
            throw new StudioException(409, "That booking is being processed; please try again in a moment.");
        }
        return new ClaimResult(row, null, stale);
    }

    /// <summary>The booking's current stored state; a booking another request is still working on is waited for briefly.</summary>
    private async Task<StudioBooking?> SettledAsync(string key, CancellationToken ct)
    {
        var until = DateTime.UtcNow + SettleWait;
        while (true)
        {
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (row is null || row.State is StudioBooking.BOOKED or StudioBooking.CANCELLED) return row;
            if (DateTime.UtcNow - row.UpdatedUtc >= StaleClaim || DateTime.UtcNow >= until) return row;
            await Task.Delay(300, ct);
        }
    }

    private async Task SaveAsync(StudioBooking row, CancellationToken ct)
    {
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task SaveBestEffortAsync(StudioBooking row)
    {
        try
        {
            row.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not restore a booking's state");
        }
    }

    /// <summary>Gives the claim back when Mindbody refused the booking.</summary>
    private async Task ReleaseAsync(StudioBooking row)
    {
        try
        {
            _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release a booking claim");
            _db.Entry(row).State = EntityState.Detached;
        }
    }

    // =========================================================================================

    /// <summary>Mindbody reads the offset it is sent, so a site-local date goes out as the real instant of the site's midnight.</summary>
    private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone) => SiteClock.FromWallClock(day.ToDateTime(TimeOnly.MinValue), zone);

    private static string OwnerKey(string identity) => identity.Trim().ToUpperInvariant();
    private static string ClassKey(string clientId, int classId) => $"class:{clientId}:{classId}";
    private static string AppointmentKey(string clientId, string natural) => $"appointment:{clientId}:{natural}";

    private static StudioBookingResponse ToResponse(StudioBooking b) => new()
    {
        BookingId = b.MindbodyId ?? 0,
        Type = b.Kind,
        Status = b.State == StudioBooking.CANCELLED ? "cancelled" : b.State == StudioBooking.BOOKED ? "booked" : b.State.ToLowerInvariant(),
        ClassId = b.ClassId,
        SessionTypeId = b.SessionTypeId,
        StaffId = b.StaffId,
        LocationId = b.LocationId,
        StartTime = b.StartTime,
        EndTime = b.EndTime,
    };
}
