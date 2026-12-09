using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio features: class and session-time listings, bookings and cancellations for shoppers and for the
/// front desk, and the trainer list.
/// Every write follows one order: claim (a primary-key row that outlives the request) -> Mindbody call -> record
/// the result on the claim. A repeated request meets the claim, waits for the first request's result and returns it.
/// </summary>
public class StudioService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";
    private const int MaxListDays = 366;
    // A Pending/Cancelling claim older than this belongs to a request that died; its owner is replaced.
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    // How far ahead a class or appointment is searched for when only its id is known.
    private const int SearchAheadDays = 400;

    private readonly MindbodyGateway _gateway;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, AppIdentityDbContext db, UserManager<ApplicationUser> users,
        TimeProvider time, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _db = db;
        _users = users;
        _time = time;
        _logger = logger;
    }

    // ================================================================== F1 classes

    public async Task<StudioClassListDto> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var clock = await _gateway.GetClockAsync(ct);
        var today = clock.Today;
        DateOnly fromDay, toDay;
        if (from is null && to is null)
        {
            fromDay = today;
            toDay = today.AddDays(7);
        }
        else
        {
            fromDay = from is null ? today : ParseDay(from, "from", clock);
            toDay = to is null ? fromDay.AddDays(7) : ParseDay(to, "to", clock);
        }
        ValidateRange(fromDay, toDay);

        var (classes, truncated) = await _gateway.GetClassesAsync(clock, fromDay, toDay, null, ct);
        var now = clock.Now;
        var result = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
        foreach (var c in classes)
        {
            if (!IsAttendable(c, clock, now, out var start, out var end)) continue;
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < fromDay || day > toDay) continue;
            var spots = c.WebCapacity is int wc ? wc - (c.WebBooked ?? 0) : (int?)null;
            if (c.MaxCapacity is int mc) spots = Math.Min(spots ?? int.MaxValue, mc - (c.TotalBooked ?? 0));
            result.Add((start, new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, start, end,
                c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name, spots)));
        }
        return new StudioClassListDto(result.OrderBy(r => r.Start).Select(r => r.Dto).ToList(), truncated);
    }

    /// <summary>
    /// Mindbody gives class times as the studio's wall clock; the offset that comes with them is not the studio's,
    /// so the wall clock is taken and the studio's own zone attached.
    /// </summary>
    private static bool TimesOf(MindbodyPublicApi.Models.Class c, SiteClock clock, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        start = clock.At(c.StartDateTime.Value.DateTime);
        end = clock.At(c.EndDateTime.Value.DateTime);
        return true;
    }

    /// <summary>A class a shopper can attend: on the schedule, shown to clients, open for online sign-up, with a place left.</summary>
    private static bool IsAttendable(MindbodyPublicApi.Models.Class c, SiteClock clock, DateTimeOffset now,
        out DateTimeOffset start, out DateTimeOffset end)
    {
        if (!TimesOf(c, clock, out start, out end)) return false;
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (start <= now) return false;
        if (c.WebCapacity is int wc && (wc <= 0 || (c.WebBooked ?? 0) >= wc)) return false;
        if (c.MaxCapacity is int mc && (c.TotalBooked ?? 0) >= mc) return false;
        return true;
    }

    // ================================================================== F2 session times

    public async Task<StudioSlotListDto> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
        if (string.IsNullOrWhiteSpace(from)) throw StudioException.BadRequest("from is required.");
        if (string.IsNullOrWhiteSpace(to)) throw StudioException.BadRequest("to is required.");
        var clock = await _gateway.GetClockAsync(ct);
        var fromDay = ParseDay(from, "from", clock);
        var toDay = ParseDay(to, "to", clock);
        ValidateRange(fromDay, toDay);

        var types = await _gateway.GetSessionTypesAsync(false, ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId)
                   ?? throw StudioException.NotFound("There is no such session type.");
        var kind = type.Type?.ToString();
        if (string.Equals(kind, "Class", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "Enrollment", StringComparison.OrdinalIgnoreCase))
            throw StudioException.BadRequest("That session type is not a one-to-one session.");
        if ((type.DefaultTimeLength ?? type.StaffTimeLength) is not int minutes || minutes <= 0)
            throw StudioException.Unprocessable("That session type has no set length.");

        var raw = await _gateway.GetActiveSessionTimesAsync(sessionTypeId.Value, ct);
        var times = new List<TimeOnly>();
        foreach (var s in raw)
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw new StudioException(502, "The studio returned session times that could not be read.");
            times.Add(t);
        }
        times.Sort();

        var now = clock.Now;
        var slots = new List<StudioSlotDto>();
        for (var day = fromDay; day <= toDay; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var start = clock.TryAt(day, t);
                if (start is null) continue; // that wall-clock time does not exist on a spring-forward day
                if (start.Value <= now) continue;
                slots.Add(new StudioSlotDto(start.Value, clock.FromInstant(start.Value.AddMinutes(minutes))));
            }
        }
        return new StudioSlotListDto(type.Id!.Value, type.Name, slots);
    }

    // ================================================================== F5 trainers

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated) = await _gateway.GetStaffAsync(ct);
        var dtos = staff.Where(s => s.Id is not < 0) // the studio's built-in system accounts are not trainers
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
            s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio,
            s.ImageUrl, s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
        return new StudioTrainerListDto(dtos, truncated);
    }

    // ================================================================== F3/F6 booking a class

    public async Task<StudioBookingDto> BookClassAsync(string userName, ClassBookingRequest request, bool asFrontDesk, CancellationToken ct)
    {
        if (request.ClassId is not int classId || classId <= 0) throw StudioException.BadRequest("classId is required.");
        var client = await EnsureClientAsync(userName, request, ct);
        var (row, mine, recovered) = await ClaimBookingAsync(userName, ClassKind, classId.ToString(CultureInfo.InvariantCulture), ct);
        if (!mine) return ToDto(row);

        var settled = false;
        try
        {
            var clock = await _gateway.GetClockAsync(ct);
            if (recovered)
            {
                // A previous attempt died in the middle: the studio may already hold the booking.
                var known = await TryFindVisitAsync(clock, client.MindbodyClientId!, classId, null, ct);
                if (known is not null)
                {
                    var found = await SettleBookingAsync(userName, ClassKind, row.TargetKey, known.Value.Id, classId, null, null, null, known.Value.Start, known.Value.End, ct);
                    settled = true;
                    return ToDto(found);
                }
            }

            var (cls, start, end) = await FindClassAsync(clock, classId, asFrontDesk, ct);

            AddClientToClassVisit visit;
            try
            {
                visit = await _gateway.AddToClassAsync(client.MindbodyClientId!, classId, ct);
            }
            catch (StudioWriteException ex)
            {
                // The studio may hold the booking already (an earlier attempt, a twin request) or the connection may
                // have failed after it acted: look it up by the class before deciding.
                var known = await TryFindVisitAsync(clock, client.MindbodyClientId!, classId, start, ct);
                if (known is not null)
                {
                    var found = await SettleBookingAsync(userName, ClassKind, row.TargetKey, known.Value.Id, classId, null, null, null, start, end, ct);
                    settled = true;
                    return ToDto(found);
                }
                if (ex.Ambiguous)
                {
                    _logger.LogWarning("Class booking outcome unknown for {ClassId}; claim left for reconciliation", classId);
                    settled = true; // leave the claim Pending: the next request or takeover reconciles it
                    throw new StudioException(503, "The booking could not be confirmed yet; please try again.", ex);
                }
                throw;
            }

            if (visit.Id is null)
                throw StudioException.Conflict("The class is full; you were not given a place.");

            var done = await SettleBookingAsync(userName, ClassKind, row.TargetKey, visit.Id, classId, null, null, null, start, end, ct);
            settled = true;
            return ToDto(done);
        }
        finally
        {
            if (!settled) await ReleaseBookingAsync(userName, ClassKind, row.TargetKey);
        }
    }

    /// <summary>The class must exist, be on the schedule, and (for shoppers) be one a shopper can attend.</summary>
    private async Task<(MindbodyPublicApi.Models.Class Class, DateTimeOffset Start, DateTimeOffset End)> FindClassAsync(
        SiteClock clock, int classId, bool asFrontDesk, CancellationToken ct)
    {
        var today = clock.Today;
        var (classes, _) = await _gateway.GetClassesAsync(clock, today, today.AddDays(SearchAheadDays), new[] { classId }, ct);
        var c = classes.FirstOrDefault(x => x.Id == classId) ?? throw StudioException.NotFound("There is no such class on the timetable.");
        if (asFrontDesk)
        {
            // The front desk may place a shopper in any class in the timetable, whatever its online settings.
            if (!TimesOf(c, clock, out var s, out var e)) throw StudioException.NotFound("There is no such class on the timetable.");
            if (c.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
            if (s <= clock.Now) throw StudioException.Conflict("That class has already started.");
            if (c.MaxCapacity is int mc && (c.TotalBooked ?? 0) >= mc) throw StudioException.Conflict("That class is full.");
            return (c, s, e);
        }
        if (!IsAttendable(c, clock, clock.Now, out var start, out var end))
            throw StudioException.Conflict("That class cannot be booked.");
        return (c, start, end);
    }

    private async Task<(long Id, DateTimeOffset Start, DateTimeOffset End)?> TryFindVisitAsync(
        SiteClock clock, string clientId, int classId, DateTimeOffset? classStart, CancellationToken ct)
    {
        var from = classStart is null ? clock.Today : DateOnly.FromDateTime(classStart.Value.DateTime);
        var to = classStart is null ? clock.Today.AddDays(SearchAheadDays) : from;
        var visits = await _gateway.GetVisitsAsync(clock, clientId, from, to, ct);
        var v = visits.FirstOrDefault(x => x.ClassId == classId && x.Id is not null && x.LateCancelled != true
                                           && !IsCancelled(x));
        if (v?.Id is null || v.StartDateTime is null || v.EndDateTime is null) return null;
        return (v.Id.Value, clock.At(v.StartDateTime.Value.DateTime), clock.At(v.EndDateTime.Value.DateTime));
    }

    private static bool IsCancelled(Visit v) =>
        v.AppointmentStatus is not null && v.AppointmentStatus.ToString()!.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    // ================================================================== F3 booking an appointment

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is not int sessionTypeId) throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.LocationId is not int locationId) throw StudioException.BadRequest("locationId is required.");
        if (request.StartTime is not DateTimeOffset requested) throw StudioException.BadRequest("startTime is required.");

        var client = await EnsureClientAsync(userName, request, ct);
        // The key is the person and the thing asked for: a retry that finds a different trainer free is still the same intent.
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{sessionTypeId}:{locationId}:{requested.UtcDateTime:yyyyMMddTHHmmZ}");
        var (row, mine, recovered) = await ClaimBookingAsync(userName, AppointmentKind, key, ct);
        if (!mine) return ToDto(row);

        var settled = false;
        try
        {
            var clock = await _gateway.GetClockAsync(ct);
            var start = clock.FromInstant(requested);
            var day = DateOnly.FromDateTime(start.DateTime);

            if (recovered)
            {
                var known = await TryFindAppointmentAsync(clock, client.MindbodyClientId!, sessionTypeId, locationId, start, ct);
                if (known is not null)
                {
                    var found = await SettleBookingAsync(userName, AppointmentKind, key, known.Value.Id, null, sessionTypeId, locationId, known.Value.StaffId, start, known.Value.End, ct);
                    settled = true;
                    return ToDto(found);
                }
            }

            var (staffId, end) = await FindBookableAsync(clock, sessionTypeId, locationId, request.StaffId, start, day, ct);

            Appointment appt;
            try
            {
                appt = await _gateway.AddAppointmentAsync(client.MindbodyClientId!, locationId, sessionTypeId, staffId, start, ct);
            }
            catch (StudioWriteException ex)
            {
                var known = await TryFindAppointmentAsync(clock, client.MindbodyClientId!, sessionTypeId, locationId, start, ct);
                if (known is not null)
                {
                    var found = await SettleBookingAsync(userName, AppointmentKind, key, known.Value.Id, null, sessionTypeId, locationId, known.Value.StaffId, start, known.Value.End, ct);
                    settled = true;
                    return ToDto(found);
                }
                if (ex.Ambiguous)
                {
                    _logger.LogWarning("Appointment booking outcome unknown; claim left for reconciliation");
                    settled = true;
                    throw new StudioException(503, "The booking could not be confirmed yet; please try again.", ex);
                }
                throw;
            }

            if (appt.Id is null) throw new StudioException(502, "The studio did not confirm the appointment.");
            var apptEnd = appt.EndDateTime is null ? end : clock.At(appt.EndDateTime.Value.DateTime);
            var done = await SettleBookingAsync(userName, AppointmentKind, key, appt.Id, null, sessionTypeId, locationId, appt.StaffId ?? staffId, start, apptEnd, ct);
            settled = true;
            return ToDto(done);
        }
        finally
        {
            if (!settled) await ReleaseBookingAsync(userName, AppointmentKind, key);
        }
    }

    private async Task<(long StaffId, DateTimeOffset End)> FindBookableAsync(SiteClock clock, int sessionTypeId, int locationId,
        long? staffId, DateTimeOffset start, DateOnly day, CancellationToken ct)
    {
        var types = await _gateway.GetSessionTypesAsync(false, ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId) ?? throw StudioException.NotFound("There is no such session type.");
        var online = await _gateway.GetSessionTypesAsync(true, ct);
        if (online.All(t => t.Id != sessionTypeId)) throw StudioException.Conflict("That session type cannot be booked online.");
        var kind = type.Type?.ToString();
        if (string.Equals(kind, "Class", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "Enrollment", StringComparison.OrdinalIgnoreCase))
            throw StudioException.BadRequest("That session type is not a one-to-one session.");
        var locations = await _gateway.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != locationId)) throw StudioException.NotFound("There is no such studio location.");
        if (start <= clock.Now) throw StudioException.Conflict("That time has already passed.");

        // A session can only start on one of the studio's active session times.
        var active = await _gateway.GetActiveSessionTimesAsync(sessionTypeId, ct);
        var onGrid = active.Any(a => TimeOnly.TryParse(a, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                                     && t == TimeOnly.FromDateTime(start.DateTime));
        if (!onGrid) throw StudioException.Conflict("That time is not available.");

        var items = await _gateway.GetBookableItemsAsync(clock, sessionTypeId, locationId, day, ct);
        foreach (var a in items.OrderBy(i => i.Staff?.Id))
        {
            // Availability times are the studio's wall clock.
            if (a.StartDateTime is null || a.Staff?.Id is null) continue;
            if (staffId is not null && a.Staff.Id != staffId) continue;
            if (a.Location?.Id is int l && l != locationId) continue;
            var from = clock.At(a.StartDateTime.Value.DateTime);
            var lastStart = a.BookableEndDateTime is null
                ? (a.EndDateTime is null ? from : clock.At(a.EndDateTime.Value.DateTime))
                : clock.At(a.BookableEndDateTime.Value.DateTime);
            if (start < from || start > lastStart) continue;
            var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 0;
            return (a.Staff.Id.Value, clock.FromInstant(start.AddMinutes(minutes)));
        }
        throw StudioException.Conflict("That time is not available.");
    }

    private async Task<(long Id, long? StaffId, DateTimeOffset End)?> TryFindAppointmentAsync(SiteClock clock, string clientId,
        int sessionTypeId, int locationId, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var list = await _gateway.GetAppointmentsAsync(clock, clientId, null, day, day, ct);
        foreach (var a in list)
        {
            if (a.Id is null || a.StartDateTime is null) continue;
            if (a.SessionTypeId != sessionTypeId || (a.LocationId is int l && l != locationId)) continue;
            if (clock.At(a.StartDateTime.Value.DateTime) != start) continue;
            if (a.Status?.ToString()?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true) continue;
            var end = a.EndDateTime is null ? start : clock.At(a.EndDateTime.Value.DateTime);
            return (a.Id.Value, a.StaffId, end);
        }
        return null;
    }

    // ================================================================== F4 cancelling

    public Task<StudioCancelDto> CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, ClassKind, ct);

    public Task<StudioCancelDto> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, AppointmentKind, ct);

    private async Task<StudioCancelDto> CancelAsync(string userName, long bookingId, string kind, CancellationToken ct)
    {
        if (bookingId <= 0) throw StudioException.BadRequest("bookingId is not valid.");
        if (bookingId > int.MaxValue)
            throw StudioException.NotFound("There is no such booking.");

        var clientRow = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName && c.State == StudioClaimState.Done, ct);
        var clock = await _gateway.GetClockAsync(ct);

        StudioBooking? existing = null;
        for (var attempt = 0; attempt < 3 && existing is null; attempt++)
        {
            existing = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);
            if (existing is null)
            {
                // Not placed through this application: it is the shopper's only if the studio says it is theirs.
                if (clientRow is null) throw StudioException.NotFound("There is no such booking.");
                existing = await AdoptBookingAsync(clock, clientRow.MindbodyClientId!, userName, kind, bookingId, ct)
                           ?? throw StudioException.NotFound("There is no such booking.");
            }
        }
        if (existing is null) throw StudioException.NotFound("There is no such booking.");
        var key = existing.TargetKey;

        // Compare-and-set Done -> Cancelling; a retried cancel finds Cancelling (waits) or Cancelled (same success).
        for (; ; )
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.TargetKey == key, ct)
                      ?? throw StudioException.NotFound("There is no such booking.");
            if (row.MindbodyBookingId != bookingId) throw StudioException.NotFound("There is no such booking.");

            if (row.State == StudioClaimState.Cancelled) return new StudioCancelDto(bookingId, "cancelled");
            var stale = _time.GetUtcNow().UtcDateTime - row.UpdatedUtc > StaleClaim;
            if (row.State == StudioClaimState.Pending) throw StudioException.NotFound("There is no such booking.");
            if (row.State == StudioClaimState.Cancelling && !stale)
            {
                await Task.Delay(PollInterval, ct);
                continue;
            }

            var recovered = row.State == StudioClaimState.Cancelling;
            row.State = StudioClaimState.Cancelling;
            row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            row.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                continue;
            }

            var clientId = clientRow?.MindbodyClientId
                           ?? (await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct))?.MindbodyClientId
                           ?? throw StudioException.NotFound("There is no such booking.");
            var settled = false;
            try
            {
                if (recovered && await IsGoneAsync(clock, kind, clientId, row, ct))
                {
                    await SettleCancelAsync(userName, kind, key, StudioClaimState.Cancelled);
                    settled = true;
                    return new StudioCancelDto(bookingId, "cancelled");
                }
                try
                {
                    if (kind == ClassKind)
                        await _gateway.RemoveFromClassAsync(clientId, row.ClassId!.Value, (int)bookingId, ct);
                    else
                        await _gateway.CancelAppointmentAsync(bookingId, ct);
                }
                catch (StudioWriteException ex)
                {
                    // Already cancelled (an earlier attempt, a twin request) or the connection failed after it acted.
                    if (await IsGoneAsync(clock, kind, clientId, row, ct))
                    {
                        await SettleCancelAsync(userName, kind, key, StudioClaimState.Cancelled);
                        settled = true;
                        return new StudioCancelDto(bookingId, "cancelled");
                    }
                    if (ex.Ambiguous)
                    {
                        settled = true; // stays Cancelling; the next request or takeover settles it
                        throw new StudioException(503, "The cancellation could not be confirmed yet; please try again.", ex);
                    }
                    throw;
                }
                await SettleCancelAsync(userName, kind, key, StudioClaimState.Cancelled);
                settled = true;
                return new StudioCancelDto(bookingId, "cancelled");
            }
            finally
            {
                // The studio refused: the booking is still live.
                if (!settled) await SettleCancelAsync(userName, kind, key, StudioClaimState.Done);
            }
        }
    }

    private async Task<bool> IsGoneAsync(SiteClock clock, string kind, string clientId, StudioBooking row, CancellationToken ct)
    {
        try
        {
            if (kind == ClassKind)
            {
                var day = row.StartTime is null ? clock.Today : DateOnly.FromDateTime(row.StartTime.Value.DateTime);
                var visits = await _gateway.GetVisitsAsync(clock, clientId, day, day, ct);
                return !visits.Any(v => v.Id == row.MindbodyBookingId && v.LateCancelled != true && !IsCancelled(v));
            }
            var d = row.StartTime is null ? clock.Today : DateOnly.FromDateTime(row.StartTime.Value.DateTime);
            var appts = await _gateway.GetAppointmentsAsync(clock, clientId, new[] { checked((int)row.MindbodyBookingId!.Value) }, d, d, ct);
            var a = appts.FirstOrDefault(x => x.Id == row.MindbodyBookingId);
            return a is null || a.Status?.ToString()?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (StudioException)
        {
            return false; // cannot tell: not proven gone
        }
    }

    /// <summary>A booking made outside this application: record it for its owner once the studio confirms it is theirs.</summary>
    private async Task<StudioBooking?> AdoptBookingAsync(SiteClock clock, string clientId, string userName, string kind, long bookingId, CancellationToken ct)
    {
        var today = clock.Today;
        StudioBooking? adopted = null;
        if (kind == ClassKind)
        {
            var visits = await _gateway.GetVisitsAsync(clock, clientId, today.AddDays(-1), today.AddDays(SearchAheadDays), ct);
            var v = visits.FirstOrDefault(x => x.Id == bookingId && x.ClientId == clientId && x.ClassId is not null && !IsCancelled(x));
            if (v is null) return null;
            adopted = new StudioBooking
            {
                UserName = userName, Kind = kind, TargetKey = v.ClassId!.Value.ToString(CultureInfo.InvariantCulture),
                State = StudioClaimState.Done, MindbodyBookingId = bookingId, ClassId = v.ClassId,
                StartTime = v.StartDateTime is null ? null : clock.At(v.StartDateTime.Value.DateTime),
                EndTime = v.EndDateTime is null ? null : clock.At(v.EndDateTime.Value.DateTime)
            };
        }
        else
        {
            var appts = await _gateway.GetAppointmentsAsync(clock, clientId, new[] { checked((int)bookingId) }, today.AddDays(-1), today.AddDays(SearchAheadDays), ct);
            var a = appts.FirstOrDefault(x => x.Id == bookingId && x.ClientId == clientId
                                              && x.Status?.ToString()?.Contains("cancel", StringComparison.OrdinalIgnoreCase) != true);
            if (a?.StartDateTime is null) return null;
            var start = clock.At(a.StartDateTime.Value.DateTime);
            adopted = new StudioBooking
            {
                UserName = userName, Kind = kind,
                TargetKey = string.Create(CultureInfo.InvariantCulture, $"{a.SessionTypeId}:{a.LocationId}:{start.UtcDateTime:yyyyMMddTHHmmZ}"),
                State = StudioClaimState.Done, MindbodyBookingId = bookingId, SessionTypeId = a.SessionTypeId,
                LocationId = a.LocationId, StaffId = a.StaffId, StartTime = start,
                EndTime = a.EndDateTime is null ? null : clock.At(a.EndDateTime.Value.DateTime)
            };
        }
        _db.StudioBookings.Add(adopted);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // A twin request recorded it first (or a row exists under that key): use whatever is there.
            _db.ChangeTracker.Clear();
        }
        return await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);
    }

    private async Task SettleCancelAsync(string userName, string kind, string key, string state)
    {
        for (var i = 0; i < 5; i++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.TargetKey == key);
            if (row is null) return;
            row.State = state;
            row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            row.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (DbUpdateConcurrencyException) { }
        }
    }

    // ================================================================== the client, created once per eShop identity

    /// <summary>The shopper's Mindbody client: created on the first booking, from their eShop identity, exactly once.</summary>
    public async Task<StudioClient> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        for (; ; )
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is { State: StudioClaimState.Done }) return row;

            if (row is null)
            {
                if (details is null || !HasAnyDetail(details))
                    throw StudioException.Unprocessable("This is your first studio booking: please also give your home location, street address, city, state, postal code, date of birth, mobile number and how you heard of the studio.");
                var checkedDetails = await ValidateDetailsAsync(details, ct);
                var claim = new StudioClient { UserName = userName, State = StudioClaimState.Pending, UpdatedUtc = _time.GetUtcNow().UtcDateTime };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
                {
                    continue; // a twin request claimed it first: wait for its result
                }
                return await CreateClientAsync(userName, claim.UserName, checkedDetails, ct);
            }

            // Pending: someone else is creating the client.
            var stale = _time.GetUtcNow().UtcDateTime - row.UpdatedUtc > StaleClaim;
            if (!stale || details is null || !HasAnyDetail(details))
            {
                await Task.Delay(PollInterval, ct);
                continue;
            }
            // The request that held the claim died: take it over (compare-and-set), reconciling with the studio first.
            var taken = await ValidateDetailsAsync(details, ct);
            row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            row.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                continue;
            }
            return await CreateClientAsync(userName, userName, taken, ct);
        }
    }

    private static bool HasAnyDetail(StudioClientDetails d) =>
        d.HomeLocationId is not null || !string.IsNullOrWhiteSpace(d.City) || !string.IsNullOrWhiteSpace(d.PostalCode)
        || !string.IsNullOrWhiteSpace(d.MobilePhone) || !string.IsNullOrWhiteSpace(d.StreetAddress ?? d.AddressLine1);

    private sealed record CheckedDetails(int HomeLocationId, string? FirstName, string? LastName, string Street, string City,
        string State, string PostalCode, DateOnly BirthDate, string Mobile, string Referral);

    private async Task<CheckedDetails> ValidateDetailsAsync(StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        var street = (d.StreetAddress ?? d.AddressLine1)?.Trim();
        var dob = (d.DateOfBirth ?? d.BirthDate)?.Trim();
        var referral = (d.ReferralSource ?? d.ReferredBy)?.Trim();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(street)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(dob)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(referral)) missing.Add("referralSource");
        if (missing.Count > 0)
            throw StudioException.Unprocessable("A new studio client needs: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParse(dob, CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            && !(DateTimeOffset.TryParse(dob, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto) && (birth = DateOnly.FromDateTime(dto.DateTime)) == birth))
            throw StudioException.Unprocessable("dateOfBirth is not a valid date (use yyyy-MM-dd).");
        if (birth > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) || birth.Year < 1900)
            throw StudioException.Unprocessable("dateOfBirth is not a plausible date.");

        var locations = await _gateway.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw StudioException.Unprocessable("homeLocationId is not one of the studio's locations.");

        var referrals = await _gateway.GetReferralTypesAsync(ct);
        var match = referrals.FirstOrDefault(r => string.Equals(r, referral, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw StudioException.Unprocessable("referralSource must be one of: " + string.Join(", ", referrals) + ".");

        return new CheckedDetails(d.HomeLocationId!.Value, d.FirstName?.Trim(), d.LastName?.Trim(), street!, d.City!.Trim(),
            d.State!.Trim(), d.PostalCode!.Trim(), birth, d.MobilePhone!.Trim(), match);
    }

    private async Task<StudioClient> CreateClientAsync(string userName, string claimKey, CheckedDetails d, CancellationToken ct)
    {
        var settled = false;
        try
        {
            var user = await _users.FindByNameAsync(userName) ?? throw StudioException.NotFound("There is no such shopper.");
            var email = user.Email;
            if (string.IsNullOrWhiteSpace(email))
                throw StudioException.Unprocessable("Your account has no email address, which the studio needs.");
            var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
            var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName!;
            var last = string.IsNullOrWhiteSpace(d.LastName) ? "eShop" : d.LastName!;

            MindbodyPublicApi.Models.Client? created = await FindExistingClientAsync(email, first, last, ct);
            if (created is null)
            {
                try
                {
                    created = await _gateway.AddClientAsync(new AddClientRequest
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        AddressLine1 = d.Street,
                        City = d.City,
                        State = d.State,
                        PostalCode = d.PostalCode,
                        // A date of birth is a calendar date: send it at midnight with no offset shift.
                        BirthDate = new DateTimeOffset(d.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = d.Mobile,
                        ReferredBy = d.Referral,
                        HomeLocation = new MindbodyPublicApi.Models.Location { Id = d.HomeLocationId },
                        SendAccountEmails = false,
                        SendScheduleEmails = false,
                        SendPromotionalEmails = false
                    }, ct);
                }
                catch (StudioWriteException ex)
                {
                    // The studio may hold the client already (earlier attempt, twin instance) or the connection
                    // failed after it acted: look it up before deciding.
                    created = await FindExistingClientAsync(email, first, last, ct);
                    if (created is null)
                    {
                        if (ex.Ambiguous)
                        {
                            settled = true; // claim stays Pending; a later request reconciles it
                            throw new StudioException(503, "Your studio account could not be confirmed yet; please try again.", ex);
                        }
                        throw;
                    }
                }
            }

            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstAsync(c => c.UserName == claimKey, ct);
            row.State = StudioClaimState.Done;
            row.MindbodyClientId = created.Id;
            row.MindbodyUniqueId = created.UniqueId;
            row.HomeLocationId = d.HomeLocationId;
            row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            row.Version = Guid.NewGuid();
            await _db.SaveChangesAsync(CancellationToken.None);
            settled = true;
            _logger.LogInformation("Studio client created for an eShop identity");
            return row;
        }
        finally
        {
            if (!settled)
            {
                // The studio refused (or the request was invalid): free the claim so the next request can try again.
                _db.ChangeTracker.Clear();
                var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == claimKey);
                if (row is { State: StudioClaimState.Pending })
                {
                    _db.StudioClients.Remove(row);
                    try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { }
                }
            }
        }
    }

    private async Task<MindbodyPublicApi.Models.Client?> FindExistingClientAsync(string email, string first, string last, CancellationToken ct)
    {
        var found = await _gateway.FindClientsAsync(email, ct);
        var c = found.FirstOrDefault(x => x.Id is not null
            && string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.FirstName, first, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.LastName, last, StringComparison.OrdinalIgnoreCase));
        return c is null ? null : new MindbodyPublicApi.Models.Client { Id = c.Id, UniqueId = c.UniqueId };
    }

    public async Task<string> ResolveShopperAsync(string? shopper)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required.");
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        if (user?.UserName is null) throw StudioException.NotFound("There is no such shopper.");
        return user.UserName;
    }

    // ================================================================== claims on bookings

    private async Task<(StudioBooking Row, bool Mine, bool Recovered)> ClaimBookingAsync(string userName, string kind, string key, CancellationToken ct)
    {
        for (; ; )
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.TargetKey == key, ct);
            var now = _time.GetUtcNow().UtcDateTime;
            if (row is null)
            {
                var claim = new StudioBooking { UserName = userName, Kind = kind, TargetKey = key, State = StudioClaimState.Pending, UpdatedUtc = now };
                _db.StudioBookings.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (claim, true, false);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
                {
                    continue;
                }
            }

            if (row.State == StudioClaimState.Done) return (row, false, false);

            var stale = now - row.UpdatedUtc > StaleClaim;
            bool recovered;
            if (row.State == StudioClaimState.Cancelled)
            {
                recovered = false; // booked, then cancelled: this is a new booking
            }
            else if (stale)
            {
                recovered = row.State == StudioClaimState.Pending;
            }
            else
            {
                await Task.Delay(PollInterval, ct); // the first request is still working: wait for its result
                continue;
            }

            row.State = StudioClaimState.Pending;
            row.MindbodyBookingId = null;
            row.UpdatedUtc = now;
            row.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(ct);
                return (row, true, recovered);
            }
            catch (DbUpdateConcurrencyException)
            {
                continue;
            }
        }
    }

    private async Task<StudioBooking> SettleBookingAsync(string userName, string kind, string key, long? bookingId, int? classId,
        int? sessionTypeId, int? locationId, long? staffId, DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct)
    {
        for (var i = 0; i < 5; i++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstAsync(b => b.UserName == userName && b.Kind == kind && b.TargetKey == key);
            row.State = StudioClaimState.Done;
            row.MindbodyBookingId = bookingId;
            row.ClassId = classId;
            row.SessionTypeId = sessionTypeId;
            row.LocationId = locationId;
            row.StaffId = staffId;
            row.StartTime = start;
            row.EndTime = end;
            row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            row.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
                return row;
            }
            catch (DbUpdateConcurrencyException) { }
        }
        throw new StudioException(503, "The booking was made but could not be recorded; please try again.");
    }

    private async Task ReleaseBookingAsync(string userName, string kind, string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.TargetKey == key);
        if (row is { State: StudioClaimState.Pending })
        {
            // Nothing was booked: free the key so the next request starts clean.
            _db.StudioBookings.Remove(row);
            try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { }
        }
    }

    private static StudioBookingDto ToDto(StudioBooking r) =>
        new(r.MindbodyBookingId ?? 0, r.Kind, r.ClassId, r.SessionTypeId, r.LocationId, r.StaffId, r.StartTime, r.EndTime);

    // ================================================================== dates

    private static DateOnly ParseDay(string value, string name, SiteClock clock)
    {
        var text = value.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant)
            && text.Contains('T'))
            return DateOnly.FromDateTime(clock.FromInstant(instant).DateTime);
        throw StudioException.BadRequest($"{name} is not a valid date (use yyyy-MM-dd).");
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw StudioException.BadRequest("to must not be before from.");
        if (to.DayNumber - from.DayNumber >= MaxListDays)
            throw StudioException.BadRequest($"The range may not be longer than {MaxListDays} days.");
    }
}
