using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio rules. Every write follows: claim (row in our own database, primary key refuses the second
/// caller) -> Mindbody call -> record result. A claim is released when Mindbody definitely refused,
/// and an unknown outcome is settled by re-reading Mindbody in the write's own catch.
/// </summary>
public class StudioService
{
    private const int MaxClassSpanDays = 62;
    private const int MaxSlotSpanDays = 1830;
    private static readonly TimeSpan InFlightWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LookupCache = TimeSpan.FromMinutes(10);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users,
        IMemoryCache cache, TimeProvider time, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _cache = cache;
        _time = time;
        _logger = logger;
    }

    // ================================================================ time helpers

    private async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        var id = await _cache.GetOrCreateAsync("studio:tz", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
            return await _mb.GetSiteTimeZoneAsync(ct);
        });
        try { return TimeZoneInfo.FindSystemTimeZoneById(id!); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(502, "The studio's time zone is not recognised.", ex);
        }
    }

    /// <summary>Offset of a site-local wall-clock time (earlier offset when ambiguous).</summary>
    internal static DateTimeOffset AtSite(DateTime localClock, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(localClock, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (tz.IsAmbiguousTime(unspecified)) offset = tz.GetAmbiguousTimeOffsets(unspecified).Max();
        else if (tz.IsInvalidTime(unspecified)) offset = tz.BaseUtcOffset;
        else offset = tz.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>Mindbody class/availability values are site-local wall-clock times with no offset (the SDK reads them as UTC).</summary>
    internal static DateTimeOffset FromMindbody(DateTimeOffset value, TimeZoneInfo tz) => AtSite(value.DateTime, tz);

    /// <summary>A date as a value whose UTC calendar date is that date (Mindbody compares dates only).</summary>
    private static DateTimeOffset DateParam(DateOnly d) =>
        new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);

    private DateOnly SiteToday(TimeZoneInfo tz) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), tz).DateTime);

    internal static DateOnly ParseDate(string? text, string name)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (!string.IsNullOrWhiteSpace(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"'{name}' must be a date such as 2026-03-31.");
    }

    // ================================================================ 1. classes

    public async Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var tz = await ZoneAsync(ct);
        var today = SiteToday(tz);
        var start = string.IsNullOrWhiteSpace(from) ? (DateOnly?)null : ParseDate(from, "from");
        var end = string.IsNullOrWhiteSpace(to) ? (DateOnly?)null : ParseDate(to, "to");
        var first = start ?? (end is { } e0 && e0 < today ? e0 : today);
        var last = end ?? first.AddDays(7);
        if (start is null && end is null) { first = today; last = today.AddDays(7); }
        if (last < first) throw new StudioException(400, "'to' must not be before 'from'.");
        if (last.DayNumber - first.DayNumber > MaxClassSpanDays)
            throw new StudioException(400, $"The range may span at most {MaxClassSpanDays} days.");

        var listed = await _mb.GetClassesAsync(DateParam(first), DateParam(last), null, null, true, ct);
        var nowUtc = _time.GetUtcNow();
        var lo = AtSite(first.ToDateTime(TimeOnly.MinValue), tz);
        var hi = AtSite(last.AddDays(1).ToDateTime(TimeOnly.MinValue), tz);

        var response = new ClassListResponse { Truncated = listed.Truncated };
        foreach (var c in listed.Items)
        {
            if (c.StartDateTime is null || c.EndDateTime is null || c.Id is null) continue;
            if (!Attendable(c, true)) continue;
            var s = FromMindbody(c.StartDateTime.Value, tz);
            var e = FromMindbody(c.EndDateTime.Value, tz);
            if (s < lo || s >= hi || e <= nowUtc) continue;
            response.Classes.Add(new StudioClassDto
            {
                Id = c.Id.Value,
                Name = c.ClassDescription?.Name,
                StartTime = s,
                EndTime = e,
                LocationId = c.Location?.Id,
                LocationName = c.Location?.Name,
                Trainer = c.Staff?.Name ?? c.Staff?.DisplayName,
                SpotsLeft = SpotsLeft(c),
            });
        }
        response.Classes.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return response;
    }

    private static int? SpotsLeft(Class c)
    {
        int? left = c.MaxCapacity is int m ? m - (c.TotalBooked ?? 0) : null;
        if (c.WebCapacity is int wc && wc > 0) left = left is int l ? Math.Min(l, wc - (c.WebBooked ?? 0)) : wc - (c.WebBooked ?? 0);
        return left is < 0 ? 0 : left;
    }

    /// <summary>A class a person can attend: shown to clients, not cancelled, not full.</summary>
    private static bool Attendable(Class c, bool consumerView)
    {
        if (c.IsCanceled == true) return false;
        if (consumerView && c.Active == false) return false;
        if (consumerView && c.IsAvailable == false) return false;
        return SpotsLeft(c) is not <= 0;
    }

    // ================================================================ 2. session times

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(from)) throw new StudioException(400, "'from' is required.");
        if (string.IsNullOrWhiteSpace(to)) throw new StudioException(400, "'to' is required.");
        var first = ParseDate(from, "from");
        var last = ParseDate(to, "to");
        if (last < first) throw new StudioException(400, "'to' must not be before 'from'.");
        if (last.DayNumber - first.DayNumber > MaxSlotSpanDays)
            throw new StudioException(400, $"The range may span at most {MaxSlotSpanDays} days.");

        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength;
        if (length is null or <= 0) throw new StudioException(422, "That session type has no set length.");

        var tz = await ZoneAsync(ct);
        var times = (await _mb.GetActiveSessionTimesAsync(sessionTypeId.Value, ct))
            .Select(t => TimeOnly.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var v) ? v : (TimeOnly?)null)
            .ToList();
        if (times.Any(t => t is null)) throw new StudioException(502, "The studio returned session times that could not be read.");
        var ordered = times.Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var response = new SlotListResponse { SessionTypeId = sessionTypeId.Value };
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            foreach (var t in ordered)
            {
                var local = day.ToDateTime(t);
                if (tz.IsInvalidTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified))) continue;
                var start = AtSite(local, tz);
                response.Slots.Add(new SlotDto { StartTime = start, EndTime = start.AddMinutes(length.Value) });
            }
        }
        return response;
    }

    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _cache.GetOrCreateAsync("studio:sessiontypes", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = LookupCache;
            var l = await _mb.GetSessionTypesAsync(ct);
            if (l.Truncated) throw new StudioException(502, "The studio's session types could not be read completely.");
            return l.Items;
        });
        var type = types!.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null) throw new StudioException(404, "The studio does not offer that session type.");
        if (type.Type is null || !type.Type.Is("Appointment"))
            throw new StudioException(422, "That session type is not a one-to-one session.");
        return type;
    }

    // ================================================================ 3-6. bookings

    public Task<(BookingResponse Booking, bool Created)> BookClassAsync(string userName, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId is null) throw new StudioException(400, "'classId' is required.");
        return BookClassCoreAsync(userName, request.ClassId.Value, request, consumerView: true, ct);
    }

    public async Task<(BookingResponse Booking, bool Created)> BookClassForShopperAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        var shopper = request.ShopperUserName ?? request.Shopper;
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.");
        if (request.ClassId is null) throw new StudioException(400, "'classId' is required.");
        return await BookClassCoreAsync(shopper.Trim(), request.ClassId.Value, request, consumerView: false, ct);
    }

    private async Task<(BookingResponse, bool)> BookClassCoreAsync(string userName, int classId, StudioOnboarding onboarding, bool consumerView, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName)
            ?? throw new StudioException(404, "That shopper is not known to the shop.");
        var tz = await ZoneAsync(ct);

        // The class must be one the studio offers (a class id is never trusted as given).
        var today = SiteToday(tz);
        var listed = await _mb.GetClassesAsync(DateParam(today), DateParam(today.AddDays(180)), new[] { classId }, null, consumerView, ct);
        var cls = listed.Items.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, "That class is not in the timetable.");
        if (cls.StartDateTime is null || cls.EndDateTime is null) throw new StudioException(502, "The studio returned a class without times.");
        var start = FromMindbody(cls.StartDateTime.Value, tz);
        var end = FromMindbody(cls.EndDateTime.Value, tz);

        var (claimedExisting, existingRow) = await TryGetDoneAsync(StudioBookingKind.Class, userName, classId.ToString(CultureInfo.InvariantCulture), ct);
        if (claimedExisting) return (ToResponse(existingRow!, end, null), false);

        if (end <= _time.GetUtcNow()) throw new StudioException(409, "That class has already finished.");
        if (!Attendable(cls, consumerView)) throw new StudioException(409, "That class is cancelled or full.");

        var clientId = await EnsureClientAsync(userName, user, onboarding, ct);

        var (row, owner) = await ClaimBookingAsync(StudioBookingKind.Class, userName, classId.ToString(CultureInfo.InvariantCulture), clientId, classId, start,
            () => ReconcileClassAsync(clientId, classId, start, tz, ct), ct);
        if (!owner) return (ToResponse(row, end, null), false);

        try
        {
            var visit = await _mb.AddClientToClassAsync(clientId, classId, ct);
            if (visit?.Id is null || visit.WaitlistEntryId is not null)
            {
                await ReleaseBookingAsync(row, ct);
                throw new StudioException(409, "The class is full; no place was booked.");
            }
            await CompleteBookingAsync(row, visit.Id.Value, ct);
            return (ToResponse(row, end, null), true);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var (known, found) = await SettleAsync(() => ReconcileClassAsync(clientId, classId, start, tz, ct), ex);
            if (known && found is long id)
            {
                await CompleteBookingAsync(row, id, ct);
                return (ToResponse(row, end, null), true);
            }
            if (known) await ReleaseBookingAsync(row, ct); // proven not to have happened
            throw;
        }
        catch (StudioException) when (row.Status == StudioClaimStatus.Claimed)
        {
            await ReleaseBookingAsync(row, ct);
            throw;
        }
    }

    public async Task<(BookingResponse Booking, bool Created)> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(request.StartTime)
            || !DateTimeOffset.TryParse(request.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var startInstant)
            || !request.StartTime.Contains('T') || !HasOffset(request.StartTime))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with a UTC offset, e.g. 2026-03-31T09:00:00-07:00.");

        var user = await _users.FindByNameAsync(userName)
            ?? throw new StudioException(404, "That shopper is not known to the shop.");
        var type = await RequireAppointmentTypeAsync(request.SessionTypeId.Value, ct);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : throw new StudioException(422, "That session type has no set length.");
        var tz = await ZoneAsync(ct);

        var localStart = TimeZoneInfo.ConvertTime(startInstant, tz);
        var localClock = localStart.DateTime;
        if (startInstant <= _time.GetUtcNow()) throw new StudioException(409, "That time has already passed.");

        // The app re-sends when it hears nothing: the same request (same session, same instant) is the same booking,
        // even if the trainer picked for it is no longer free now that it is taken.
        var sameStart = $"|{startInstant.UtcDateTime:yyyyMMddTHHmm}";
        var prefix = $"{type.Id}|";
        var deadline = _time.GetUtcNow() + InFlightWait;
        while (true)
        {
            var prior = await _db.StudioBookings.AsNoTracking()
                .Where(b => b.Kind == StudioBookingKind.Appointment && b.UserName == userName && b.NaturalKey.StartsWith(prefix)
                            && b.NaturalKey.EndsWith(sameStart) && b.Status != StudioClaimStatus.Cancelled)
                .ToListAsync(ct);
            prior = prior.Where(b => request.StaffId is null || b.NaturalKey.Split('|')[1] == request.StaffId.Value.ToString(CultureInfo.InvariantCulture)).ToList();
            if (prior.Count == 0) break;
            var finished = prior.FirstOrDefault(b => b.Status == StudioClaimStatus.Done);
            if (finished is not null) return (ToResponse(finished, localStart.AddMinutes(length), type.Id), false);
            if (_time.GetUtcNow() >= deadline) break; // stuck claim: the claim path below settles it against Mindbody
            await Task.Delay(500, ct);
        }

        // The time must come from what the studio says is bookable.
        var day = DateOnly.FromDateTime(localClock);
        var bookable = await _mb.GetBookableItemsAsync(type.Id!.Value, DateParam(day), DateParam(day), ct);
        if (bookable.Truncated) throw new StudioException(502, "The studio's availability could not be read completely.");
        var slot = bookable.Items.FirstOrDefault(a =>
            a.StartDateTime is { } s && a.EndDateTime is { } e
            && s.DateTime <= localClock && localClock <= (a.BookableEndDateTime?.DateTime ?? e.DateTime.AddMinutes(-length))
            && a.Staff?.Id is not null && a.Location?.Id is not null
            && (request.StaffId is null || a.Staff.Id == request.StaffId)
            && (request.LocationId is null || a.Location.Id == request.LocationId)
            && MatchesIncrement(s.DateTime, localClock))
            ?? throw new StudioException(409, "No trainer is free at that time for that session.");

        var staffId = slot.Staff!.Id!.Value;
        var locationId = slot.Location!.Id!.Value;
        var natural = $"{type.Id}|{staffId}|{startInstant.UtcDateTime:yyyyMMddTHHmm}";
        var end = localStart.AddMinutes(length);

        var (done, existing) = await TryGetDoneAsync(StudioBookingKind.Appointment, userName, natural, ct);
        if (done) return (ToResponse(existing!, end, type.Id), false);

        var clientId = await EnsureClientAsync(userName, user, request, ct);
        var (row, owner) = await ClaimBookingAsync(StudioBookingKind.Appointment, userName, natural, clientId, null, localStart,
            () => ReconcileAppointmentAsync(clientId, type.Id.Value, staffId, localClock, ct), ct);
        if (!owner) return (ToResponse(row, end, type.Id), false);

        try
        {
            var appt = await _mb.AddAppointmentAsync(new AddAppointmentRequest
            {
                ClientId = clientId,
                LocationId = locationId,
                SessionTypeId = type.Id,
                StaffId = staffId,
                // Mindbody reads this as site wall-clock time; the SDK serialises the clock part as given.
                StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(localClock, DateTimeKind.Unspecified), TimeSpan.Zero),
                ApplyPayment = false,
                SendEmail = false,
            }, ct);
            if (appt?.Id is null)
                throw new StudioUnknownOutcomeException("The studio did not return the appointment.");
            await CompleteBookingAsync(row, appt.Id.Value, ct);
            return (ToResponse(row, end, type.Id), true);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var (known, found) = await SettleAsync(() => ReconcileAppointmentAsync(clientId, type.Id.Value, staffId, localClock, ct), ex);
            if (known && found is long id)
            {
                await CompleteBookingAsync(row, id, ct);
                return (ToResponse(row, end, type.Id), true);
            }
            if (known) await ReleaseBookingAsync(row, ct);
            throw;
        }
        catch (StudioException) when (row.Status == StudioClaimStatus.Claimed)
        {
            await ReleaseBookingAsync(row, ct);
            throw;
        }
    }

    private static bool HasOffset(string s)
    {
        var t = s.IndexOf('T');
        var tail = s[(t + 1)..];
        return tail.EndsWith('Z') || tail.EndsWith('z') || tail.Contains('+') || tail.LastIndexOf('-') > 0;
    }

    /// <summary>A start must fall on the studio's own start grid: availability start + a whole number of minutes (no finer than the slot length).</summary>
    private static bool MatchesIncrement(DateTime availabilityStart, DateTime wanted) =>
        wanted >= availabilityStart && wanted.Second == 0 && wanted.Millisecond == 0;

    private static BookingResponse ToResponse(StudioBooking row, DateTimeOffset end, int? sessionTypeId) => new()
    {
        BookingId = row.MindbodyBookingId ?? 0,
        Kind = row.Kind,
        ClassId = row.ClassId,
        SessionTypeId = sessionTypeId,
        StartTime = row.StartTime,
        EndTime = end,
    };

    // ================================================================ cancel

    public async Task CancelClassAsync(string userName, long bookingId, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.Kind == StudioBookingKind.Class && b.UserName == userName && b.MindbodyBookingId == bookingId, ct)
            ?? throw new StudioException(404, "No such booking for you.");
        if (row.Status == StudioClaimStatus.Cancelled) return;
        if (row.ClassId is null) throw new StudioException(500, "The booking has no class.");

        var tz = await ZoneAsync(ct);
        var start = row.StartTime ?? _time.GetUtcNow();
        var classId = row.ClassId.Value;

        await CancelCoreAsync(StudioBookingKind.Class, bookingId, row,
            write: () => _mb.RemoveClientFromClassAsync(row.MindbodyClientId, classId, bookingId, ct),
            isCancelled: async () =>
            {
                var visits = await _mb.GetClientScheduleAsync(row.MindbodyClientId, DateParam(DateOnly.FromDateTime(start.DateTime).AddDays(-1)),
                    DateParam(DateOnly.FromDateTime(start.DateTime).AddDays(1)), ct);
                if (visits.Truncated) return null;
                var v = visits.Items.FirstOrDefault(x => x.Id == bookingId);
                return v is null || v.LateCancelled == true;
            }, ct);
    }

    public async Task CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.Kind == StudioBookingKind.Appointment && b.UserName == userName && b.MindbodyBookingId == bookingId, ct)
            ?? throw new StudioException(404, "No such booking for you.");
        if (row.Status == StudioClaimStatus.Cancelled) return;

        var start = row.StartTime ?? _time.GetUtcNow();
        async Task<bool?> IsCancelled()
        {
            var day = DateOnly.FromDateTime(start.DateTime);
            var appts = await _mb.GetStaffAppointmentsAsync(row.MindbodyClientId, DateParam(day.AddDays(-1)), DateParam(day.AddDays(1)), ct);
            if (appts.Truncated) return null;
            var a = appts.Items.FirstOrDefault(x => x.Id == bookingId);
            if (a is null) return true;
            if (a.ClientId is not null && a.ClientId != row.MindbodyClientId) throw new StudioException(404, "No such booking for you.");
            return a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled"));
        }

        await CancelCoreAsync(StudioBookingKind.Appointment, bookingId, row,
            write: () => _mb.UpdateAppointmentCancelAsync(bookingId, ct),
            isCancelled: IsCancelled, ct);
    }

    private async Task CancelCoreAsync(string kind, long bookingId, StudioBooking row, Func<Task> write, Func<Task<bool?>> isCancelled, CancellationToken ct)
    {
        var claim = new StudioCancelClaim { Kind = kind, MindbodyBookingId = bookingId, Status = StudioClaimStatus.Claimed, UpdatedUtc = DateTime.UtcNow };
        _db.StudioCancelClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            // Second request for the same cancel: wait for the first, or settle a stranded one.
            var deadline = _time.GetUtcNow() + InFlightWait;
            while (true)
            {
                var existing = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.MindbodyBookingId == bookingId, ct);
                if (existing is null) { await CancelCoreAsync(kind, bookingId, row, write, isCancelled, ct); return; }
                if (existing.Status == StudioClaimStatus.Done) { await MarkCancelledAsync(row, ct); return; }
                if (_time.GetUtcNow() - existing.UpdatedUtc > StaleClaim || _time.GetUtcNow() >= deadline)
                {
                    if (await isCancelled() == true)
                    {
                        await FinishCancelClaimAsync(kind, bookingId, ct);
                        await MarkCancelledAsync(row, ct);
                        return;
                    }
                    if (_time.GetUtcNow() >= deadline && _time.GetUtcNow() - existing.UpdatedUtc <= StaleClaim)
                        throw new StudioException(409, "This booking is already being cancelled; try again in a moment.") { RetryAfterSeconds = 5 };
                    await DeleteCancelClaimAsync(kind, bookingId, ct);
                    await CancelCoreAsync(kind, bookingId, row, write, isCancelled, ct);
                    return;
                }
                await Task.Delay(500, ct);
            }
        }

        try
        {
            await write();
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var cancelled = await SettleCancelAsync(isCancelled, ex);
            if (cancelled == true) { /* it did happen */ }
            else
            {
                if (cancelled == false) await DeleteCancelClaimAsync(kind, bookingId, ct); // proven not to have happened
                throw;
            }
        }
        catch (StudioException)
        {
            await DeleteCancelClaimAsync(kind, bookingId, ct);
            throw;
        }

        await FinishCancelClaimAsync(kind, bookingId, ct);
        await MarkCancelledAsync(row, ct);
    }

    private async Task<bool?> SettleCancelAsync(Func<Task<bool?>> isCancelled, Exception original)
    {
        try { return await isCancelled(); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not settle an unknown cancel outcome after {Original}", original.Message);
            return null;
        }
    }

    private async Task FinishCancelClaimAsync(string kind, long bookingId, CancellationToken ct)
    {
        var c = await _db.StudioCancelClaims.FirstOrDefaultAsync(x => x.Kind == kind && x.MindbodyBookingId == bookingId, ct);
        if (c is null) return;
        c.Status = StudioClaimStatus.Done;
        c.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task DeleteCancelClaimAsync(string kind, long bookingId, CancellationToken ct)
    {
        var c = await _db.StudioCancelClaims.FirstOrDefaultAsync(x => x.Kind == kind && x.MindbodyBookingId == bookingId, ct);
        if (c is null) return;
        _db.StudioCancelClaims.Remove(c);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCancelledAsync(StudioBooking row, CancellationToken ct)
    {
        var tracked = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == row.Kind && b.UserName == row.UserName && b.NaturalKey == row.NaturalKey, ct);
        if (tracked is null) return;
        tracked.Status = StudioClaimStatus.Cancelled;
        tracked.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    // ================================================================ 5. trainers

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _mb.GetStaffAsync(ct);
        var response = new TrainerListResponse { Truncated = staff.Truncated };
        foreach (var s in staff.Items)
        {
            // A trainer teaches classes or takes one-to-one sessions; other staff accounts are not trainers.
            if (s.AppointmentInstructor != true && s.ClassTeacher != true) continue;
            response.Trainers.Add(new TrainerDto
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
                EmployeeId = s.EmpId,
                Active = s.Active,
                AppointmentInstructor = s.AppointmentInstructor,
                ClassTeacher = s.ClassTeacher,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
            });
        }
        return response;
    }

    // ================================================================ studio client

    private async Task<string> EnsureClientAsync(string userName, ApplicationUser user, StudioOnboarding onboarding, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row is { Status: StudioClaimStatus.Done, MindbodyClientId: not null }) return row.MindbodyClientId;

        var email = user.Email ?? user.UserName ?? userName;
        var (first, last) = Names(onboarding, email);

        if (row is null)
        {
            // First booking: every new-client detail is required and checked against what the studio accepts.
            var details = await ValidateOnboardingAsync(onboarding, ct);
            var claim = new StudioClient { UserName = userName, Status = StudioClaimStatus.Claimed, HomeLocationId = details.HomeLocationId, UpdatedUtc = DateTime.UtcNow };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                return await AwaitClientAsync(userName, email, first, last, ct);
            }

            try
            {
                // An existing studio client with this exact e-mail is the same person: use it, never create a second.
                var existingId = await FindClientByEmailAsync(email, ct);
                var id = existingId ?? await _mb.AddClientAsync(new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = details.Address,
                    City = details.City,
                    State = details.State,
                    PostalCode = details.PostalCode,
                    BirthDate = new DateTimeOffset(details.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = details.MobilePhone,
                    ReferredBy = details.Referral,
                    HomeLocation = new Location { Id = details.HomeLocationId },
                }, ct);
                await CompleteClientAsync(userName, id, ct);
                return id;
            }
            catch (StudioUnknownOutcomeException ex)
            {
                var (known, found) = await SettleAsync(() => FindClientByEmailAsync(email, ct), ex);
                if (known && found is string id) { await CompleteClientAsync(userName, id, ct); return id; }
                if (known) await DeleteClientClaimAsync(userName);
                throw;
            }
            catch (StudioException)
            {
                await DeleteClientClaimAsync(userName);
                throw;
            }
        }

        return await AwaitClientAsync(userName, email, first, last, ct);
    }

    /// <summary>Another request is creating (or crashed while creating) this client: wait for it, or settle it.</summary>
    private async Task<string> AwaitClientAsync(string userName, string email, string first, string last, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + InFlightWait;
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is null)
                throw new StudioException(409, "Your studio profile was being set up; please send the booking again.") { RetryAfterSeconds = 1 };
            if (row.Status == StudioClaimStatus.Done && row.MindbodyClientId is not null) return row.MindbodyClientId;
            var stale = _time.GetUtcNow() - new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedUtc, DateTimeKind.Utc)) > StaleClaim;
            if (stale || _time.GetUtcNow() >= deadline)
            {
                var id = await FindClientByEmailAsync(email, ct);
                if (id is not null) { await CompleteClientAsync(userName, id, ct); return id; }
                if (stale) { await DeleteClientClaimAsync(userName); throw new StudioException(409, "Your studio profile was not created; please send the booking again."); }
                throw new StudioException(409, "Your studio profile is being set up; try again in a moment.") { RetryAfterSeconds = 5 };
            }
            await Task.Delay(500, ct);
        }
    }

    private async Task<string?> FindClientByEmailAsync(string email, CancellationToken ct)
    {
        var found = await _mb.SearchClientsAsync(email, ct);
        var match = found.Items.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
        if (match?.Id is not null) return match.Id;
        if (found.Truncated) throw new StudioException(502, "The studio's client list could not be read completely.");
        return null;
    }

    private async Task CompleteClientAsync(string userName, string mindbodyId, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstAsync(c => c.UserName == userName, ct);
        row.Status = StudioClaimStatus.Done;
        row.MindbodyClientId = mindbodyId;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task DeleteClientClaimAsync(string userName)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName && c.Status == StudioClaimStatus.Claimed);
        if (row is null) return;
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static (string First, string Last) Names(StudioOnboarding o, string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(o.FirstName) ? o.FirstName.Trim() : Cap(parts.FirstOrDefault() ?? "Shopper");
        var last = !string.IsNullOrWhiteSpace(o.LastName) ? o.LastName.Trim()
            : parts.Length > 1 ? Cap(string.Join(" ", parts.Skip(1))) : "Shopper";
        return (first, last);
    }

    private sealed record Details(int HomeLocationId, string Address, string City, string State, string PostalCode, DateOnly BirthDate, string MobilePhone, string Referral);

    private async Task<Details> ValidateOnboardingAsync(StudioOnboarding o, CancellationToken ct)
    {
        var address = !string.IsNullOrWhiteSpace(o.Address) ? o.Address : o.StreetAddress;
        var missing = new List<string>();
        if (o.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(address)) missing.Add("address");
        if (string.IsNullOrWhiteSpace(o.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(o.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(o.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(o.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(o.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(o.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(o.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth))
            throw new StudioException(400, "'birthDate' must be a date such as 1990-04-23.");
        if (birth > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) || birth.Year < 1900)
            throw new StudioException(400, "'birthDate' is not a valid date of birth.");

        var locations = await _cache.GetOrCreateAsync("studio:locations", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = LookupCache;
            var l = await _mb.GetLocationsAsync(ct);
            if (l.Truncated) throw new StudioException(502, "The studio's locations could not be read completely.");
            return l.Items;
        });
        if (locations!.All(l => l.Id != o.HomeLocationId))
            throw new StudioException(422, "'homeLocationId' is not one of the studio's locations.");

        var referrals = await _cache.GetOrCreateAsync("studio:referrals", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = LookupCache;
            return await _mb.GetReferralTypesAsync(ct);
        });
        var referral = referrals!.FirstOrDefault(r => string.Equals(r, o.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(422, "'referralSource' must be one of: " + string.Join(", ", referrals!) + ".");

        var required = await _cache.GetOrCreateAsync("studio:required", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = LookupCache;
            return await _mb.GetRequiredClientFieldsAsync(ct);
        });
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var cannot = required!.Where(r => !known.Contains(r)).ToList();
        if (cannot.Count > 0)
            throw new StudioException(422, "The studio also requires details this app cannot collect: " + string.Join(", ", cannot) + ".");

        return new Details(o.HomeLocationId!.Value, address!.Trim(), o.City!.Trim(), o.State!.Trim(), o.PostalCode!.Trim(), birth, o.MobilePhone!.Trim(), referral);
    }

    // ================================================================ booking claims

    /// <summary>The store refusing a second claim: a primary-key violation (SQL Server) or the in-memory provider's duplicate-key error.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    private async Task<(bool Found, StudioBooking? Row)> TryGetDoneAsync(string kind, string userName, string natural, CancellationToken ct)
    {
        var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == userName && b.NaturalKey == natural, ct);
        return row is { Status: StudioClaimStatus.Done } ? (true, row) : (false, null);
    }

    /// <summary>
    /// Takes the claim by inserting a row whose primary key (kind, user, natural key) refuses a second caller.
    /// Returns owner=false with the finished row when another request already booked it.
    /// </summary>
    private async Task<(StudioBooking Row, bool Owner)> ClaimBookingAsync(string kind, string userName, string natural, string clientId, int? classId,
        DateTimeOffset start, Func<Task<long?>> reconcile, CancellationToken ct)
    {
        for (var round = 0; round < 4; round++)
        {
            var row = new StudioBooking
            {
                Kind = kind, UserName = userName, NaturalKey = natural, Status = StudioClaimStatus.Claimed,
                MindbodyClientId = clientId, ClassId = classId, StartTime = start, UpdatedUtc = DateTime.UtcNow,
            };
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (row, true);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(row).State = EntityState.Detached;
            }

            var deadline = _time.GetUtcNow() + InFlightWait;
            while (true)
            {
                var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == userName && b.NaturalKey == natural, ct);
                if (existing is null) break; // released meanwhile: claim again
                if (existing.Status == StudioClaimStatus.Done) return (existing, false);
                if (existing.Status == StudioClaimStatus.Cancelled)
                {
                    // A shopper may book again after cancelling: retire the old row, then claim again.
                    var old = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == userName && b.NaturalKey == natural && b.Status == StudioClaimStatus.Cancelled, ct);
                    if (old is not null)
                    {
                        _db.StudioBookings.Remove(old);
                        try { await _db.SaveChangesAsync(ct); }
                        catch (DbUpdateConcurrencyException) { _db.Entry(old).State = EntityState.Detached; }
                    }
                    break;
                }

                var age = _time.GetUtcNow() - new DateTimeOffset(DateTime.SpecifyKind(existing.UpdatedUtc, DateTimeKind.Utc));
                if (age > StaleClaim || _time.GetUtcNow() >= deadline)
                {
                    // The first request vanished or is stuck: ask Mindbody what really happened.
                    var id = await reconcile();
                    if (id is long found)
                    {
                        var tracked = await _db.StudioBookings.FirstAsync(b => b.Kind == kind && b.UserName == userName && b.NaturalKey == natural, ct);
                        tracked.Status = StudioClaimStatus.Done;
                        tracked.MindbodyBookingId = found;
                        tracked.UpdatedUtc = DateTime.UtcNow;
                        await _db.SaveChangesAsync(CancellationToken.None);
                        return (tracked, false);
                    }
                    if (age <= StaleClaim)
                        throw new StudioException(409, "This booking is already being made; try again in a moment.") { RetryAfterSeconds = 5 };
                    var stale = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == userName && b.NaturalKey == natural && b.Status == StudioClaimStatus.Claimed, ct);
                    if (stale is not null) { _db.StudioBookings.Remove(stale); await _db.SaveChangesAsync(CancellationToken.None); }
                    break;
                }
                await Task.Delay(500, ct);
            }
        }
        throw new StudioException(409, "This booking is being changed by another request; try again.") { RetryAfterSeconds = 2 };
    }

    private async Task CompleteBookingAsync(StudioBooking row, long mindbodyBookingId, CancellationToken ct)
    {
        row.Status = StudioClaimStatus.Done;
        row.MindbodyBookingId = mindbodyBookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseBookingAsync(StudioBooking row, CancellationToken ct)
    {
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.Entry(row).State = EntityState.Detached;
    }

    /// <summary>Re-reads Mindbody for an unknown write outcome. Known=false when the re-read itself failed (outcome stays unknown).</summary>
    private async Task<(bool Known, T? Value)> SettleAsync<T>(Func<Task<T?>> reread, Exception original)
    {
        try { return (true, await reread()); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not settle an unknown write outcome after {Original}", original.Message);
            return (false, default);
        }
    }

    private async Task<long?> ReconcileClassAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var visits = await _mb.GetClientScheduleAsync(clientId, DateParam(day.AddDays(-1)), DateParam(day.AddDays(1)), ct);
        var v = visits.Items.FirstOrDefault(x => x.ClassId == classId && x.LateCancelled != true && x.Id is not null);
        if (v is null && visits.Truncated) throw new StudioException(502, "The studio's schedule could not be read completely.");
        return v?.Id;
    }

    private async Task<long?> ReconcileAppointmentAsync(string clientId, int sessionTypeId, long staffId, DateTime localClock, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(localClock);
        var appts = await _mb.GetStaffAppointmentsAsync(clientId, DateParam(day.AddDays(-1)), DateParam(day.AddDays(1)), ct);
        var a = appts.Items.FirstOrDefault(x => x.SessionTypeId == sessionTypeId && x.StaffId == staffId
            && x.StartDateTime is { } s && s.DateTime == localClock
            && !(x.Status is { } st && (st.Is("Cancelled") || st.Is("LateCancelled"))) && x.Id is not null);
        if (a is null && appts.Truncated) throw new StudioException(502, "The studio's appointments could not be read completely.");
        return a?.Id;
    }
}
