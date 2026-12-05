using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio features on top of Mindbody. Mindbody is the system of record: a shopper's studio client is found by a
/// deterministic client id derived from their eShop user id, and every booking is looked up in the client's own
/// schedule, so a request the mobile app repeats is answered with the booking that already exists.
/// </summary>
public class StudioService
{
    private const int MaxRangeDays = 731;
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly MindbodyGateway _mb;
    private readonly UserManager<ApplicationUser> _users;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, UserManager<ApplicationUser> users, CatalogContext db, ILogger<StudioService> logger)
    {
        _mb = mb;
        _users = users;
        _db = db;
        _logger = logger;
    }

    // ---------------------------------------------------------------- local booking record

    /// <summary>Remembers who holds a booking so a later cancel (or its repeat) can be judged.</summary>
    private async Task RecordBookingAsync(string kind, long bookingId, ApplicationUser user, CancellationToken ct)
    {
        if (bookingId <= 0) return;
        var existing = await _db.StudioBookings.FindAsync(new object[] { kind, bookingId }, ct);
        if (existing != null) return;
        _db.StudioBookings.Add(new StudioBooking { Kind = kind, MindbodyBookingId = bookingId, UserId = user.Id });
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); } // the same booking was recorded by a concurrent request
    }

    private async Task MarkCancelledAsync(StudioBooking? record, CancellationToken ct)
    {
        if (record == null || record.Status == StudioBooking.STATUS_CANCELLED) return;
        record.Status = StudioBooking.STATUS_CANCELLED;
        record.CancelledUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- time helpers

    /// <summary>
    /// The studio sends site-local clock times with no offset, and the SDK stamps those with this server's own
    /// offset. Keep only the clock time and attach the studio's real offset for that moment.
    /// </summary>
    private static DateTimeOffset AtSite(DateTimeOffset sdkValue, TimeZoneInfo zone) => AtSite(sdkValue.DateTime, zone);

    private static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTime SiteNow(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;

    private static StudioException BadRequest(string code, string message) => new(400, code, message);

    private static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        // an ISO-8601 date-time is accepted too: its calendar date is what is meant
        if (text.Length > 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
        throw BadRequest("invalid_date", $"'{name}' must be a date such as 2026-12-31.");
    }

    // ---------------------------------------------------------------- classes

    public async Task<List<StudioClassDto>> ListClassesAsync(string? fromText, string? toText, CancellationToken ct)
    {
        var from = ParseDate(fromText, "from");
        var to = ParseDate(toText, "to");
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = DateOnly.FromDateTime(SiteNow(zone));
        var start = from ?? today;
        var end = to ?? (from.HasValue ? from.Value.AddDays(7) : today.AddDays(7));
        if (end < start) throw BadRequest("invalid_range", "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxRangeDays) throw BadRequest("range_too_large", $"The range may span at most {MaxRangeDays} days.");

        var classes = await _mb.GetClassesAsync(start.ToDateTime(TimeOnly.MinValue), end.ToDateTime(TimeOnly.MinValue), null, null, true, ct);
        var now = DateTimeOffset.UtcNow;
        var result = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!IsAttendable(c) || c.Id == null || c.StartDateTime == null || c.EndDateTime == null) continue;
            var s = AtSite(c.StartDateTime.Value, zone);
            var e = AtSite(c.EndDateTime.Value, zone);
            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end || e <= now) continue;
            result.Add(ToDto(c, s, e));
        }
        return result.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
    }

    private static bool IsAttendable(Class c)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) return false;
        if (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, DateTimeOffset s, DateTimeOffset e) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = s,
        EndTime = e,
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.MaxCapacity is > 0 ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null,
    };

    // ---------------------------------------------------------------- session times

    public async Task<(int SessionTypeId, List<StudioSlotDto> Slots)> ListSlotsAsync(string? sessionTypeText, string? fromText, string? toText, CancellationToken ct)
    {
        int? sessionTypeId = null;
        if (!string.IsNullOrWhiteSpace(sessionTypeText))
        {
            if (!int.TryParse(sessionTypeText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedType))
                throw BadRequest("invalid_session_type", "'sessionTypeId' must be a number.");
            sessionTypeId = parsedType;
        }
        var from = ParseDate(fromText, "from");
        var to = ParseDate(toText, "to");
        if (sessionTypeId == null) throw BadRequest("session_type_required", "'sessionTypeId' is required.");
        if (from == null || to == null) throw BadRequest("range_required", "'from' and 'to' dates are required.");
        if (to < from) throw BadRequest("invalid_range", "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber > MaxRangeDays) throw BadRequest("range_too_large", $"The range may span at most {MaxRangeDays} days.");

        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
        var zone = await _mb.GetSiteZoneAsync(ct);
        var grid = ParseGrid(await _mb.GetActiveSessionTimesAsync(sessionTypeId.Value, ct));
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                if (zone.IsInvalidTime(wall)) continue; // a clock time that does not exist on a daylight-saving change
                var start = AtSite(wall, zone);
                var end = TimeZoneInfo.ConvertTime(start.Add(length), zone);
                slots.Add(new StudioSlotDto { StartTime = start, EndTime = end });
            }
        }
        return (sessionTypeId.Value, slots);
    }

    private async Task<SessionType> RequireAppointmentTypeAsync(int id, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == id && string.Equals(t.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase));
        return type ?? throw new StudioException(404, "unknown_session_type", $"Session type {id} is not a session the studio offers.");
    }

    private static List<TimeSpan> ParseGrid(IEnumerable<string> raw)
    {
        var set = new SortedSet<TimeSpan>();
        foreach (var s in raw)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1)) set.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) set.Add(dt.TimeOfDay);
        }
        return set.ToList();
    }

    // ---------------------------------------------------------------- clients

    private static string NewClientId(ApplicationUser user) => "eshop" + user.Id.Replace("-", "", StringComparison.Ordinal);

    private async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(401, "unknown_user", "The signed-in user is not known.");
    }

    private async Task<string?> FindClientIdAsync(ApplicationUser user, CancellationToken ct) =>
        (await _mb.FindClientAsync(NewClientId(user), ct))?.Id;

    /// <summary>Finds the shopper's studio client, creating it once (with the profile) when there is none.</summary>
    private async Task<string> EnsureClientAsync(ApplicationUser user, StudioProfile? profile, CancellationToken ct)
    {
        var existing = await FindClientIdAsync(user, ct);
        if (existing != null) return existing;

        var body = await BuildNewClientAsync(user, profile, ct);
        try
        {
            return await _mb.AddClientAsync(body, ct);
        }
        catch (StudioException) // a refused or unanswered create may mean a concurrent/repeated request created it
        {
            var created = await FindClientIdAsync(user, ct);
            if (created != null) return created;
            throw;
        }
    }

    private async Task<AddClientRequest> BuildNewClientAsync(ApplicationUser user, StudioProfile? p, CancellationToken ct)
    {
        var missing = new List<string>();
        if (p?.HomeLocationId == null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p?.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(p?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p?.PostalCode)) missing.Add("postalCode");
        if (p?.DateOfBirth == null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(p?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p?.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0 || p == null)
            throw BadRequest("client_details_required",
                "This is the shopper's first booking, so the studio needs: " + string.Join(", ", missing) + ".");

        if (p.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw BadRequest("invalid_date_of_birth", "dateOfBirth must be in the past.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != p.HomeLocationId))
            throw BadRequest("unknown_location", $"homeLocationId {p.HomeLocationId} is not one of the studio's locations: " +
                                                  string.Join(", ", locations.Select(l => l.Id)) + ".");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw BadRequest("unknown_referral_source", "referralSource must be one of: " + string.Join(", ", referrals) + ".");

        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        return new AddClientRequest
        {
            NewId = NewClientId(user),
            FirstName = string.IsNullOrWhiteSpace(p.FirstName) ? local : p.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(p.LastName) ? "eShop" : p.LastName.Trim(),
            Email = user.Email,
            AddressLine1 = p.StreetAddress!.Trim(),
            City = p.City!.Trim(),
            State = p.State!.Trim(),
            PostalCode = p.PostalCode!.Trim(),
            Country = string.IsNullOrWhiteSpace(p.Country) ? "US" : p.Country.Trim(),
            BirthDate = new DateTimeOffset(p.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = p.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = p.HomeLocationId },
        };
    }

    // ---------------------------------------------------------------- class bookings

    public Task<StudioBookingResponse> BookClassAsync(string? userName, BookClassRequest request, CancellationToken ct) =>
        BookClassCoreAsync(userName, null, request.ClassId, request, adminMode: false, ct);

    public Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken ct) =>
        BookClassCoreAsync(null, request.Shopper, request.ClassId, request, adminMode: true, ct);

    private async Task<StudioBookingResponse> BookClassCoreAsync(string? userName, string? shopper, int? classId, StudioProfile profile,
        bool adminMode, CancellationToken ct)
    {
        if (classId == null) throw BadRequest("class_required", "'classId' is required.");

        ApplicationUser user;
        if (adminMode)
        {
            if (string.IsNullOrWhiteSpace(shopper)) throw BadRequest("shopper_required", "'shopper' is required.");
            user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper) ?? await _users.FindByIdAsync(shopper)
                   ?? throw new StudioException(404, "unknown_shopper", $"No shopper '{shopper}'.");
        }
        else
        {
            user = await RequireUserAsync(userName);
        }

        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = SiteNow(zone).Date;

        // The class must exist; a shopper may only book what a shopper can attend, front desk may book any class.
        var found = await _mb.GetClassesAsync(adminMode ? today.AddDays(-366) : today, today.AddDays(MaxRangeDays), [classId.Value], null, !adminMode, ct);
        var cls = found.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime == null || cls.EndDateTime == null)
            throw new StudioException(404, "unknown_class", $"Class {classId} was not found" + (adminMode ? "." : " or is not open for booking."));
        var start = AtSite(cls.StartDateTime.Value, zone);
        var end = AtSite(cls.EndDateTime.Value, zone);

        var clientId = await EnsureClientAsync(user, profile, ct);

        using var _ = await Locks.AcquireAsync($"{clientId}|class|{classId}", ct);

        // A repeated request is answered with the booking that already exists.
        var existing = await FindClassVisitAsync(clientId, classId.Value, start, ct);
        if (existing != null) return await ClassBookedAsync(existing.Id!.Value, cls, start, end, user, ct);

        if (!adminMode && (!IsAttendable(cls) || end <= DateTimeOffset.UtcNow))
            throw new StudioException(409, "class_not_available", "That class cannot be booked.");

        try
        {
            var visit = await _mb.AddClientToClassAsync(clientId, classId.Value, ct);
            if (visit.Id == null)
                throw new StudioException(409, "class_full", "The class is full; the client was not booked.");

            // Another instance may have booked the same place at the same moment: keep the earliest visit only.
            var all = await TryListClassVisitsAsync(clientId, classId.Value, start, ct);
            var keep = all.Count > 1 ? all.Min(v => v.Id!.Value) : visit.Id.Value;
            if (keep != visit.Id.Value)
            {
                try { await _mb.RemoveClientFromClassAsync(clientId, classId.Value, visit.Id.Value, ct); }
                catch (StudioException) { _logger.LogWarning("Could not remove duplicate class visit {Visit}", visit.Id); }
            }
            return await ClassBookedAsync(keep, cls, start, end, user, ct);
        }
        catch (StudioException ex) when (ex.Status != 401)
        {
            // The studio may have booked the place before failing to answer: look again.
            var settled = (await TryListClassVisitsAsync(clientId, classId.Value, start, ct)).FirstOrDefault();
            if (settled != null) return await ClassBookedAsync(settled.Id!.Value, cls, start, end, user, ct);
            throw;
        }
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true
        || v.AppointmentStatus == MindbodyPublicApi.Models.Enums.AppointmentStatus.Cancelled
        || v.AppointmentStatus == MindbodyPublicApi.Models.Enums.AppointmentStatus.LateCancelled;

    private static bool IsBookedClassVisit(VisitWithWaitlistInfo v, int classId) =>
        v.ClassId == classId && v.Id != null && !IsCancelled(v) && v.WaitlistInfo?.WaitlistId == null;

    private async Task<StudioBookingResponse> ClassBookedAsync(long bookingId, Class cls, DateTimeOffset start, DateTimeOffset end,
        ApplicationUser user, CancellationToken ct)
    {
        await RecordBookingAsync(StudioBooking.KIND_CLASS, bookingId, user, ct);
        return ClassBooked(bookingId, cls, start, end);
    }

    private static StudioBookingResponse ClassBooked(long bookingId, Class cls, DateTimeOffset start, DateTimeOffset end) => new(Guid.NewGuid())
    {
        BookingId = bookingId,
        Kind = "class",
        ClassId = cls.Id,
        Name = cls.ClassDescription?.Name,
        StartTime = start,
        EndTime = end,
    };

    private async Task<List<VisitWithWaitlistInfo>> ListClassVisitsAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var day = classStart.DateTime.Date;
        var visits = await _mb.GetClientScheduleAsync(clientId, day, day, ct);
        return visits.Where(v => IsBookedClassVisit(v, classId)).OrderBy(v => v.Id).ToList();
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct) =>
        (await ListClassVisitsAsync(clientId, classId, classStart, ct)).FirstOrDefault();

    private async Task<List<VisitWithWaitlistInfo>> TryListClassVisitsAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        try { return await ListClassVisitsAsync(clientId, classId, classStart, ct); }
        catch (StudioException) { return new List<VisitWithWaitlistInfo>(); }
    }


    public Task<StudioCancelResponse> CancelClassBookingAsync(string? userName, long bookingId, CancellationToken ct) =>
        CancelAsync(StudioBooking.KIND_CLASS, userName, bookingId,
            v => v.Id == bookingId && v.ClassId is > 0,
            (clientId, visit, token) => _mb.RemoveClientFromClassAsync(clientId, visit.ClassId!.Value, bookingId, token), ct);

    public Task<StudioCancelResponse> CancelAppointmentBookingAsync(string? userName, long bookingId, CancellationToken ct) =>
        CancelAsync(StudioBooking.KIND_APPOINTMENT, userName, bookingId,
            v => bookingId > 0 && v.AppointmentId == bookingId,
            (_, _, token) => _mb.CancelAppointmentAsync(bookingId, token), ct);

    /// <summary>
    /// Cancels a booking the caller holds. A booking that is not theirs is refused (404, as if it did not exist);
    /// one they already cancelled is answered with success, so a cancel the mobile app repeats cannot fail.
    /// </summary>
    private async Task<StudioCancelResponse> CancelAsync(string kind, string? userName, long bookingId,
        Func<VisitWithWaitlistInfo, bool> isThisBooking, Func<string, VisitWithWaitlistInfo, CancellationToken, Task> remove, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var done = new StudioCancelResponse(Guid.NewGuid()) { BookingId = bookingId };

        var record = await _db.StudioBookings.FindAsync(new object[] { kind, bookingId }, ct);
        if (record != null && record.UserId != user.Id) throw NoSuchBooking(bookingId);
        if (record?.Status == StudioBooking.STATUS_CANCELLED) return done;

        var clientId = await FindClientIdAsync(user, ct);
        if (clientId == null)
        {
            if (record == null) throw NoSuchBooking(bookingId);
            await MarkCancelledAsync(record, ct);
            return done;
        }

        using var _ = await Locks.AcquireAsync($"{clientId}|cancel|{kind}|{bookingId}", ct);
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = SiteNow(zone).Date;

        var visits = await _mb.GetClientScheduleAsync(clientId, today.AddDays(-1), today.AddDays(MaxRangeDays), ct);
        var visit = visits.FirstOrDefault(isThisBooking);
        if (visit == null || IsCancelled(visit))
        {
            // Not in the schedule any more: if it was ours it has been cancelled already, otherwise it never existed for us.
            if (record == null) throw NoSuchBooking(bookingId);
            await MarkCancelledAsync(record, ct);
            return done;
        }

        try
        {
            await remove(clientId, visit, ct);
        }
        catch (StudioException)
        {
            // Settle by looking again: if the booking is gone the cancel did happen.
            var again = await _mb.GetClientScheduleAsync(clientId, today.AddDays(-1), today.AddDays(MaxRangeDays), ct);
            if (again.Any(v => isThisBooking(v) && !IsCancelled(v))) throw;
        }

        record ??= await RecordAndGetAsync(kind, bookingId, user, ct);
        await MarkCancelledAsync(record, ct);
        return done;
    }

    private async Task<StudioBooking?> RecordAndGetAsync(string kind, long bookingId, ApplicationUser user, CancellationToken ct)
    {
        await RecordBookingAsync(kind, bookingId, user, ct);
        return await _db.StudioBookings.FindAsync(new object[] { kind, bookingId }, ct);
    }

    private static StudioException NoSuchBooking(long id) => new(404, "unknown_booking", $"No booking {id} for this shopper.");

    // ---------------------------------------------------------------- appointment bookings

    public async Task<StudioBookingResponse> BookAppointmentAsync(string? userName, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId == null) throw BadRequest("session_type_required", "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(request.StartTime) || !HasOffset.IsMatch(request.StartTime.Trim())
            || !DateTimeOffset.TryParse(request.StartTime.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
            throw BadRequest("invalid_start_time", "'startTime' must be an ISO-8601 date-time with its UTC offset.");

        var user = await RequireUserAsync(userName);
        var type = await RequireAppointmentTypeAsync(request.SessionTypeId.Value, ct);
        var zone = await _mb.GetSiteZoneAsync(ct);
        var startLocal = TimeZoneInfo.ConvertTime(instant, zone);
        var wall = startLocal.DateTime;
        if (startLocal <= DateTimeOffset.UtcNow) throw BadRequest("start_in_past", "That time has already passed.");

        var grid = ParseGrid(await _mb.GetActiveSessionTimesAsync(type.Id!.Value, ct));
        if (!grid.Contains(wall.TimeOfDay))
            throw new StudioException(409, "not_a_session_time", "A session cannot start at that time.");

        if (request.LocationId != null)
        {
            var locations = await _mb.GetLocationsAsync(ct);
            if (locations.All(l => l.Id != request.LocationId)) throw BadRequest("unknown_location", $"Unknown location {request.LocationId}.");
        }

        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
        var startAtSite = AtSite(wall, zone);
        var endAtSite = TimeZoneInfo.ConvertTime(startAtSite.Add(length), zone);

        using var _ = await Locks.AcquireAsync($"{user.Id}|appointment|{wall:O}", ct);

        // A repeated request is answered with the booking that already exists (its slot is no longer bookable by now).
        var knownClientId = await FindClientIdAsync(user, ct);
        if (knownClientId != null)
        {
            var existing = await FindAppointmentAsync(knownClientId, wall, type.Id.Value, request.StaffId, ct);
            if (existing != null) return await AppointmentBookedAsync(existing.AppointmentId!.Value, type, startAtSite, endAtSite, user, ct);
        }

        var availabilities = await _mb.GetBookableItemsAsync(type.Id.Value, wall.Date, request.LocationId, ct);
        var match = availabilities.FirstOrDefault(a =>
            a.StartDateTime != null && a.Staff?.Id != null && a.Location?.Id != null
            && (request.StaffId == null || a.Staff.Id == request.StaffId)
            && a.StartDateTime.Value.DateTime <= wall
            && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        if (match == null)
            throw new StudioException(409, "no_trainer_available", "No trainer is free for that session at that time.");

        var clientId = knownClientId ?? await EnsureClientAsync(user, request, ct);
        var staffId = match.Staff!.Id!.Value;
        var locationId = match.Location!.Id!.Value;

        try
        {
            var appt = await _mb.AddAppointmentAsync(clientId, type.Id.Value, locationId, staffId, wall, wall.Add(length), ct);
            return await AppointmentBookedAsync(appt.Id!.Value, type, startAtSite, endAtSite, user, ct);
        }
        catch (StudioException ex) when (ex.Status != 401)
        {
            // The studio may have booked it before failing to answer, or refused it as a double booking: look again.
            VisitWithWaitlistInfo? settled = null;
            try { settled = await FindAppointmentAsync(clientId, wall, type.Id.Value, request.StaffId, ct); } catch (StudioException) { /* still unknown */ }
            if (settled != null) return await AppointmentBookedAsync(settled.AppointmentId!.Value, type, startAtSite, endAtSite, user, ct);
            throw;
        }
    }

    private async Task<StudioBookingResponse> AppointmentBookedAsync(long id, SessionType type, DateTimeOffset start, DateTimeOffset end,
        ApplicationUser user, CancellationToken ct)
    {
        await RecordBookingAsync(StudioBooking.KIND_APPOINTMENT, id, user, ct);
        return AppointmentBooked(id, type, start, end);
    }

    private static StudioBookingResponse AppointmentBooked(long id, SessionType type, DateTimeOffset start, DateTimeOffset end) => new(Guid.NewGuid())
    {
        BookingId = id,
        Kind = "appointment",
        SessionTypeId = type.Id,
        Name = type.Name,
        StartTime = start,
        EndTime = end,
    };

    private async Task<VisitWithWaitlistInfo?> FindAppointmentAsync(string clientId, DateTime wall, int sessionTypeId, long? staffId, CancellationToken ct)
    {
        var visits = await _mb.GetClientScheduleAsync(clientId, wall.Date, wall.Date, ct);
        return visits.FirstOrDefault(v => v.AppointmentId is > 0 && !IsCancelled(v)
            && v.VisitType == sessionTypeId
            && v.StartDateTime?.DateTime == wall && (staffId == null || v.StaffId == staffId));
    }


    // ---------------------------------------------------------------- trainers

    public async Task<List<StudioTrainerDto>> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _mb.GetStaffAsync(true, ct);
        return staff
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new StudioTrainerDto
            {
                Id = s.Id,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
                Active = s.Active,
                ClassTeacher = s.ClassTeacher,
                AppointmentInstructor = s.AppointmentInstructor,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
            })
            .OrderBy(t => t.LastName).ThenBy(t => t.FirstName).ToList();
    }
}
