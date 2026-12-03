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
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio bookings. Every write follows one order: claim in our own database (a primary key the second caller
/// cannot take), call Mindbody, record the result. A write whose outcome is unknown is settled by reading
/// Mindbody back before the request answers.
/// </summary>
public class StudioService
{
    /// <summary>A claim older than this was left by a request that never finished; the next request settles it.</summary>
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(45);
    private const int MaxRangeDays = 366;
    private const int ProbeDays = 400;

    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly StudioSiteCache _siteCache;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        StudioSiteCache siteCache, ILogger<StudioService> logger)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _siteCache = siteCache;
        _logger = logger;
    }

    // =====================================================================================================
    // 1. Classes
    // =====================================================================================================

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, Guid correlationId, CancellationToken ct)
    {
        var facts = await _siteCache.GetAsync(ct);
        var today = SiteTime.Today(facts.TimeZone);
        var (fromDate, toDate) = ResolveRange(from, to, today);

        // Mindbody compares the date part only; the exact cut is made below on the site-local clock.
        var (classes, truncated, total) = await _gateway.GetClassesAsync(fromDate, toDate.AddDays(1).AddSeconds(-1), null, true, 50, ct);
        var now = SiteTime.NowWall(facts.TimeZone);

        var response = new StudioClassListResponse(correlationId) { Truncated = truncated, TotalResults = total };
        response.Classes = classes
            .Where(c => IsAttendable(c, facts, now, out _))
            .Where(c => MindbodyGateway.Wall(c.StartDateTime).Date >= fromDate && MindbodyGateway.Wall(c.StartDateTime).Date <= toDate)
            .OrderBy(c => MindbodyGateway.Wall(c.StartDateTime))
            .ThenBy(c => c.Id)
            .Select(c => ToClassDto(c, facts))
            .ToList();
        return response;
    }

    private static bool IsAttendable(Class c, StudioSiteFacts facts, DateTime nowWall, out string reason)
    {
        reason = string.Empty;
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) reason = "the class has no schedule";
        else if (c.IsCanceled == true) reason = "the class is cancelled";
        else if (c.Active == false || c.ClassDescription?.Active == false) reason = "the class is not offered to shoppers";
        else if (c.IsAvailable == false) reason = "the class is not open for booking";
        else if (c.WebCapacity is 0) reason = "the class cannot be booked online";
        else if (c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max) reason = "the class is full";
        else if (c.WebCapacity is { } web && c.WebBooked is { } webBooked && webBooked >= web) reason = "the class is full";
        else if (MindbodyGateway.Wall(c.StartDateTime) <= nowWall) reason = "the class has already started";
        else if (c.Location?.Id is { } loc && facts.Locations.All(l => l.Id != loc)) reason = "the class is not at one of the studio's locations";
        return reason.Length == 0;
    }

    private static StudioClassDto ToClassDto(Class c, StudioSiteFacts facts)
    {
        var start = SiteTime.ToOffsetLenient(MindbodyGateway.Wall(c.StartDateTime), facts.TimeZone);
        var end = SiteTime.ToOffsetLenient(MindbodyGateway.Wall(c.EndDateTime), facts.TimeZone);
        return new StudioClassDto
        {
            Id = c.Id ?? 0,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = start,
            EndTime = end,
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
            SpotsLeft = c.WebCapacity is { } web ? Math.Max(0, web - (c.WebBooked ?? c.TotalBooked ?? 0)) : null
        };
    }

    // =====================================================================================================
    // 2. Session times
    // =====================================================================================================

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, string? from, string? to, Guid correlationId, CancellationToken ct)
    {
        if (sessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        var facts = await _siteCache.GetAsync(ct);
        var type = RequireAppointmentType(facts, sessionTypeId);
        var (fromDate, toDate) = ResolveRange(from, to, SiteTime.Today(facts.TimeZone));
        var length = type.DefaultTimeLength ?? type.StaffTimeLength
            ?? throw StudioException.Unprocessable("The session type has no length, so its times cannot be listed.");

        var times = (await _gateway.GetActiveSessionTimesAsync(sessionTypeId, ct))
            .Select(t => TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var ts) ? (TimeSpan?)ts : null)
            .Where(t => t is not null)
            .Select(t => t!.Value)
            .Distinct()
            .OrderBy(t => t)
            .ToList();

        var nowUtc = DateTimeOffset.UtcNow;
        var response = new StudioSlotListResponse(correlationId) { SessionTypeId = sessionTypeId, SessionTypeName = type.Name };
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var start = SiteTime.ToOffset(day + time, facts.TimeZone);
                if (start is null || start.Value <= nowUtc) continue;
                var end = TimeZoneInfo.ConvertTime(start.Value.AddMinutes(length), facts.TimeZone);
                response.Slots.Add(new StudioSlotDto { StartTime = start.Value, EndTime = end });
            }
        }
        return response;
    }

    private static SessionType RequireAppointmentType(StudioSiteFacts facts, int sessionTypeId)
    {
        if (!facts.SessionTypes.TryGetValue(sessionTypeId, out var type))
        {
            throw StudioException.NotFound($"Session type {sessionTypeId} does not exist.");
        }
        if (!StudioSiteCache.IsAppointment(type))
        {
            throw StudioException.Unprocessable($"Session type {sessionTypeId} is not a one-to-one session.");
        }
        return type;
    }

    private static (DateTime From, DateTime To) ResolveRange(string? from, string? to, DateTime today)
    {
        var fromDate = ParseDate(from, "from");
        var toDate = ParseDate(to, "to");
        var start = fromDate ?? today;
        var end = toDate ?? (fromDate is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if ((end - start).TotalDays > MaxRangeDays) throw StudioException.BadRequest($"The range may not be longer than {MaxRangeDays} days.");
        return (start, end);
    }

    private static DateTime? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d.Date;
        // A full date-time is accepted too; its calendar date is the day meant.
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)) return dto.DateTime.Date;
        throw StudioException.BadRequest($"'{name}' must be a date like 2026-12-31.");
    }

    // =====================================================================================================
    // 3. Book
    // =====================================================================================================

    public async Task<(StudioBookingDto Booking, bool Created)> BookClassAsync(string buyerId, BookClassRequest request, Guid correlationId, CancellationToken ct)
    {
        if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        var facts = await _siteCache.GetAsync(ct);

        var cls = await FindClassAsync(request.ClassId, facts, ct)
            ?? throw StudioException.NotFound($"Class {request.ClassId} is not in the timetable.");
        if (!IsAttendable(cls, facts, SiteTime.NowWall(facts.TimeZone), out var reason))
        {
            throw StudioException.Conflict($"Class {request.ClassId} cannot be booked: {reason}.");
        }

        var client = await EnsureClientAsync(buyerId, request, facts, ct);
        return await BookClassCoreAsync(buyerId, client, cls, facts, correlationId, ct);
    }

    public async Task<(StudioBookingDto Booking, bool Created)> AdminBookClassAsync(string shopper, int classId, StudioProfileRequest? profile, Guid correlationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required.");
        if (classId <= 0) throw StudioException.BadRequest("classId is required.");

        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper)
            ?? throw StudioException.NotFound($"Shopper '{shopper}' does not exist.");
        var buyerId = user.UserName!;

        var facts = await _siteCache.GetAsync(ct);
        var known = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerId == buyerId, ct);
        string? clientId = known is { State: StudioClient.Active, MindbodyClientId: not null } ? known.MindbodyClientId : null;
        if (clientId is null && profile?.HomeLocationId is null)
        {
            throw StudioException.Conflict($"Shopper '{shopper}' is not a studio client yet: send their studio details (homeLocationId, streetAddress, city, state, postalCode, dateOfBirth, mobilePhone, referredBy), or they make their first booking themselves.");
        }

        // The whole timetable: no shopper-facing visibility rules, but a cancelled or finished class is not bookable.
        var cls = await FindClassAsync(classId, facts, ct)
            ?? throw StudioException.NotFound($"Class {classId} is not in the timetable.");
        if (cls.IsCanceled == true) throw StudioException.Conflict($"Class {classId} is cancelled.");
        if (MindbodyGateway.Wall(cls.StartDateTime) <= SiteTime.NowWall(facts.TimeZone))
        {
            throw StudioException.Conflict($"Class {classId} has already started.");
        }

        clientId ??= await EnsureClientAsync(buyerId, profile!, facts, ct);
        return await BookClassCoreAsync(buyerId, clientId, cls, facts, correlationId, ct);
    }

    private async Task<Class?> FindClassAsync(int classId, StudioSiteFacts facts, CancellationToken ct)
    {
        // A lookup by id without dates only covers one day, so always give an explicit wide window.
        var today = SiteTime.Today(facts.TimeZone);
        var (items, _, _) = await _gateway.GetClassesAsync(today.AddDays(-1), today.AddDays(ProbeDays), [classId], false, 1, ct);
        return items.FirstOrDefault(c => c.Id == classId);
    }

    private async Task<(StudioBookingDto, bool)> BookClassCoreAsync(string buyerId, string clientId, Class cls, StudioSiteFacts facts, Guid correlationId, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var startWall = MindbodyGateway.Wall(cls.StartDateTime);
        var start = SiteTime.ToOffsetLenient(startWall, facts.TimeZone);
        var end = SiteTime.ToOffsetLenient(MindbodyGateway.Wall(cls.EndDateTime), facts.TimeZone);

        StudioBooking NewRow() => new()
        {
            BuyerId = buyerId,
            Kind = StudioBooking.ClassKind,
            Target = $"c{classId}",
            ClassId = classId,
            LocationId = cls.Location?.Id,
            StartUtc = start.UtcDateTime,
            EndUtc = end.UtcDateTime,
            MindbodyClientId = clientId
        };

        async Task<bool> Reconcile(StudioBooking row, CancellationToken token)
        {
            var visits = await _gateway.GetVisitsAsync(clientId, startWall.Date.AddDays(-1), startWall.Date.AddDays(1), token);
            var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id is not null);
            if (visit is null) return false;
            row.BookingId = visit.Id;
            return true;
        }

        var result = await BookWithClaimAsync(NewRow, Reconcile, async (row, token) =>
        {
            var response = await _gateway.AddClientToClassAsync(clientId, classId, token);
            return response.Visit?.Id ?? throw new StudioException(502, "The studio system did not say which booking was made.", outcomeUnknown: true);
        }, ct);

        _logger.LogInformation("Class booking {Outcome}: buyer {Buyer}, class {ClassId}, booking {BookingId}",
            result.Created ? "created" : "replayed", buyerId, classId, result.Row.BookingId);
        return (ToBookingDto(result.Row, facts, correlationId, !result.Created), result.Created);
    }

    public async Task<(StudioBookingDto Booking, bool Created)> BookAppointmentAsync(string buyerId, BookAppointmentRequest request, Guid correlationId, CancellationToken ct)
    {
        if (request.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (!DateTimeOffset.TryParse(request.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var startInstant)
            || request.StartTime is null || !HasOffset(request.StartTime))
        {
            throw StudioException.BadRequest("startTime must be an ISO-8601 date-time with a UTC offset, as returned by the slot list.");
        }

        var facts = await _siteCache.GetAsync(ct);
        var type = RequireAppointmentType(facts, request.SessionTypeId);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength
            ?? throw StudioException.Unprocessable("The session type has no length, so it cannot be booked.");

        var startWall = SiteTime.ToWall(startInstant, facts.TimeZone);
        if (startInstant <= DateTimeOffset.UtcNow) throw StudioException.Conflict("That time has already passed.");

        // The time must be one the studio offers for this session type ...
        var times = await _gateway.GetActiveSessionTimesAsync(request.SessionTypeId, ct);
        var onGrid = times.Any(t => TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var ts) && ts == startWall.TimeOfDay);
        if (!onGrid) throw StudioException.Unprocessable("That is not a start time offered for this session type.");

        // ... and a trainer and location must be bookable then.
        var availabilities = await _gateway.GetBookableItemsAsync(request.SessionTypeId, startWall, request.LocationId, request.StaffId, ct);
        var slot = availabilities
            .Where(a => a.IsMasked != true && a.Staff?.Id is not null && a.Location?.Id is not null)
            .Where(a => MindbodyGateway.Wall(a.StartDateTime) <= startWall
                        && startWall <= (a.BookableEndDateTime is null
                            ? MindbodyGateway.Wall(a.EndDateTime).AddMinutes(-length)
                            : MindbodyGateway.Wall(a.BookableEndDateTime)))
            .Where(a => facts.Locations.Any(l => l.Id == a.Location!.Id))
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault()
            ?? throw StudioException.Conflict("No trainer is available at that time.");

        var client = await EnsureClientAsync(buyerId, request, facts, ct);

        var startOffset = SiteTime.ToOffsetLenient(startWall, facts.TimeZone);
        var endOffset = TimeZoneInfo.ConvertTime(startOffset.AddMinutes(length), facts.TimeZone);
        var locationId = slot.Location!.Id!.Value;
        var staffId = slot.Staff!.Id!.Value;

        StudioBooking NewRow() => new()
        {
            BuyerId = buyerId,
            Kind = StudioBooking.AppointmentKind,
            Target = $"a{request.SessionTypeId}:{startOffset.UtcDateTime.Ticks}",
            SessionTypeId = request.SessionTypeId,
            LocationId = locationId,
            StaffId = staffId,
            StartUtc = startOffset.UtcDateTime,
            EndUtc = endOffset.UtcDateTime,
            MindbodyClientId = client
        };

        async Task<bool> Reconcile(StudioBooking row, CancellationToken token)
        {
            var appointments = await _gateway.GetAppointmentsAsync(client, startWall.Date, startWall.Date.AddDays(1), token);
            var found = appointments.FirstOrDefault(a => a.Id is not null && !IsCancelled(a.Status)
                && (a.PartnerExternalId == row.Claim.ToString()
                    || (a.SessionTypeId == request.SessionTypeId && MindbodyGateway.Wall(a.StartDateTime) == startWall)));
            if (found is null) return false;
            row.BookingId = found.Id;
            return true;
        }

        var result = await BookWithClaimAsync(NewRow, Reconcile, async (row, token) =>
        {
            var response = await _gateway.AddAppointmentAsync(new AddAppointmentRequest
            {
                ClientId = client,
                LocationId = locationId,
                SessionTypeId = request.SessionTypeId,
                StaffId = staffId,
                StartDateTime = MindbodyGateway.Wire(startWall),
                EndDateTime = MindbodyGateway.Wire(startWall.AddMinutes(length)),
                PartnerExternalId = row.Claim.ToString(),
                ApplyPayment = false,
                SendEmail = false
            }, token);
            return response.Appointment?.Id ?? throw new StudioException(502, "The studio system did not say which booking was made.", outcomeUnknown: true);
        }, ct);

        _logger.LogInformation("Appointment booking {Outcome}: buyer {Buyer}, session type {Type}, booking {BookingId}",
            result.Created ? "created" : "replayed", buyerId, request.SessionTypeId, result.Row.BookingId);
        return (ToBookingDto(result.Row, facts, correlationId, !result.Created), result.Created);
    }

    private static bool HasOffset(string value) =>
        value.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
        || System.Text.RegularExpressions.Regex.IsMatch(value, @"[+-]\d{2}:?\d{2}$");

    private static bool IsCancelled(Status? status) =>
        status is not null && (status == Status.Cancelled || status == Status.LateCancelled);

    private static StudioBookingDto ToBookingDto(StudioBooking row, StudioSiteFacts facts, Guid correlationId, bool replayed) => new(correlationId)
    {
        BookingId = row.BookingId ?? 0,
        Kind = row.Kind == StudioBooking.ClassKind ? "class" : "appointment",
        ClassId = row.ClassId,
        SessionTypeId = row.SessionTypeId,
        LocationId = row.LocationId,
        StartTime = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), facts.TimeZone),
        EndTime = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc, DateTimeKind.Utc)), facts.TimeZone),
        Status = "booked",
        Replayed = replayed
    };

    // ---- the claim -> call -> record order ------------------------------------------------------------------------

    private sealed record ClaimResult(StudioBooking Row, bool Created);

    private async Task<ClaimResult> BookWithClaimAsync(
        Func<StudioBooking> newRow,
        Func<StudioBooking, CancellationToken, Task<bool>> reconcile,
        Func<StudioBooking, CancellationToken, Task<long>> book,
        CancellationToken ct)
    {
        var (row, won) = await ClaimBookingAsync(newRow, reconcile, ct);
        if (!won) return new ClaimResult(row, false);

        try
        {
            // Mindbody does not refuse the same place twice, so look first: the booking may be there already
            // (made before this app recorded it, or by a request whose record was lost).
            if (await reconcile(row, ct))
            {
                _logger.LogInformation("Booking already exists at Mindbody; recording it instead of booking again");
                row.State = StudioBooking.Booked;
                await SaveBookingAsync(row, ct);
                return new ClaimResult(row, false);
            }

            row.BookingId = await book(row, ct);
            row.State = StudioBooking.Booked;
            await SaveBookingAsync(row, ct);
            return new ClaimResult(row, true);
        }
        catch (StudioException ex)
        {
            // Whatever the refusal or failure, Mindbody may already hold the booking: read it back first.
            bool found;
            try
            {
                found = await reconcile(row, ct);
            }
            catch (StudioException settleFailure)
            {
                if (ex.OutcomeUnknown)
                {
                    // Cannot tell: the claim stays Pending and the next request for it settles it.
                    _logger.LogWarning("Booking outcome unknown and could not be settled yet: {Message}", settleFailure.Message);
                    throw new StudioException(504, "We could not confirm whether the booking was made; please try again in a minute.", true, inner: ex);
                }
                await ReleaseAsync(row);
                throw;
            }

            if (found)
            {
                _logger.LogWarning("Booking settled by reading Mindbody back after: {Message}", ex.Message);
                row.State = StudioBooking.Booked;
                await SaveBookingAsync(row, ct);
                return new ClaimResult(row, true);
            }

            await ReleaseAsync(row);
            if (ex.OutcomeUnknown) throw new StudioException(504, "The booking could not be confirmed; please try again.", true, inner: ex);
            throw;
        }
    }

    private async Task<(StudioBooking Row, bool Won)> ClaimBookingAsync(
        Func<StudioBooking> newRow, Func<StudioBooking, CancellationToken, Task<bool>> reconcile, CancellationToken ct)
    {
        var fresh = newRow();
        for (var turn = 0; turn < 80; turn++)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.BuyerId == fresh.BuyerId && b.Kind == fresh.Kind && b.Target == fresh.Target, ct);

            if (row is null)
            {
                fresh.UpdatedUtc = DateTime.UtcNow;
                _db.StudioBookings.Add(fresh);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (fresh, true);
                }
                catch (DbUpdateException)
                {
                    // Someone else claimed it first (the primary key refused us): look at their row.
                    _db.ChangeTracker.Clear();
                    continue;
                }
            }

            switch (row.State)
            {
                case StudioBooking.Booked:
                    return (row, false);

                case StudioBooking.Cancelled:
                    // Booking again after cancelling: take the row over.
                    Reset(row, fresh);
                    if (await TrySaveAsync(row, ct)) return (row, true);
                    continue;

                default: // Pending, or Cancelling by another request
                    if (DateTime.UtcNow - row.UpdatedUtc < StaleClaim)
                    {
                        await Task.Delay(400, ct);
                        continue;
                    }
                    if (row.State == StudioBooking.Cancelling)
                    {
                        throw StudioException.Conflict("This booking is being cancelled; try again in a moment.");
                    }
                    // A Pending claim nobody finished: did Mindbody get the booking?
                    if (await reconcile(row, ct))
                    {
                        row.State = StudioBooking.Booked;
                        row.Version++;
                        row.UpdatedUtc = DateTime.UtcNow;
                        if (await TrySaveAsync(row, ct)) return (row, false);
                        continue;
                    }
                    Reset(row, fresh);
                    if (await TrySaveAsync(row, ct)) return (row, true);
                    continue;
            }
        }
        throw StudioException.Conflict("A booking for this is already in progress; try again in a moment.");
    }

    private static void Reset(StudioBooking row, StudioBooking fresh)
    {
        row.State = StudioBooking.Pending;
        row.Claim = Guid.NewGuid();
        row.BookingId = null;
        row.ClassId = fresh.ClassId;
        row.SessionTypeId = fresh.SessionTypeId;
        row.LocationId = fresh.LocationId;
        row.StaffId = fresh.StaffId;
        row.StartUtc = fresh.StartUtc;
        row.EndUtc = fresh.EndUtc;
        row.MindbodyClientId = fresh.MindbodyClientId;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version++;
    }

    /// <summary>Saves a change that must win against a concurrent one; false when it lost.</summary>
    private async Task<bool> TrySaveAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task SaveBookingAsync(StudioBooking row, CancellationToken ct)
    {
        row.Version++;
        row.UpdatedUtc = DateTime.UtcNow;
        // The booking exists at Mindbody now; a lost race here must not hide that.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                var snapshot = (row.State, row.BookingId);
                _db.ChangeTracker.Clear();
                var current = await _db.StudioBookings.FirstOrDefaultAsync(
                    b => b.BuyerId == row.BuyerId && b.Kind == row.Kind && b.Target == row.Target, ct);
                if (current is null) return;
                current.State = snapshot.State;
                current.BookingId = snapshot.BookingId;
                current.Version++;
                current.UpdatedUtc = DateTime.UtcNow;
                row = current;
            }
        }
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        try
        {
            _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex, "Could not release the claim for {Buyer} {Target}", row.BuyerId, row.Target);
        }
    }

    // =====================================================================================================
    // Client: created once per shopper
    // =====================================================================================================

    private async Task<string> EnsureClientAsync(string buyerId, StudioProfileRequest profile, StudioSiteFacts facts, CancellationToken ct)
    {
        StudioClient? claim = null;
        for (var turn = 0; turn < 80 && claim is null; turn++)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.BuyerId == buyerId, ct);

            if (row is { State: StudioClient.Active, MindbodyClientId: not null }) return row.MindbodyClientId;

            if (row is not null && DateTime.UtcNow - row.UpdatedUtc < StaleClaim)
            {
                await Task.Delay(400, ct);
                continue;
            }

            // Nobody has made this client (or a claim was left unfinished): it is ours to make, so the details are needed.
            var details = ValidateProfile(profile, facts);

            if (row is null)
            {
                var fresh = new StudioClient { BuyerId = buyerId, HomeLocationId = details.HomeLocationId, State = StudioClient.Creating };
                _db.StudioClients.Add(fresh);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    claim = fresh;
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();
                }
            }
            else
            {
                row.UpdatedUtc = DateTime.UtcNow;
                row.HomeLocationId = details.HomeLocationId;
                row.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                    claim = row;
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();
                }
            }
        }
        if (claim is null) throw StudioException.Conflict("Your studio profile is being created; try again in a moment.");

        var user = await _users.FindByNameAsync(buyerId);
        var email = user?.Email ?? (buyerId.Contains('@') ? buyerId : null);
        var info = ValidateProfile(profile, facts);

        // Mindbody has no name for an eShop identity, so one is made from what we do know (the shopper may give their own).
        var firstName = info.FirstName ?? DeriveFirstName(email, buyerId);
        var lastName = info.LastName ?? "Shopper";

        async Task<ClientDuplicate?> FindByEmail()
        {
            if (string.IsNullOrWhiteSpace(email)) return null;
            var matches = await _gateway.GetClientDuplicatesAsync(email, firstName, lastName, ct);
            return matches.FirstOrDefault(d => d.Id is not null && string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase));
        }

        try
        {
            // The shopper may already be a client of the studio under this email (e.g. they were created before this app kept a record).
            var existing = await FindByEmail();
            string clientId;
            long? uniqueId;
            if (existing is not null)
            {
                _logger.LogInformation("Studio client for {Buyer} already exists at Mindbody; linking it", buyerId);
                clientId = existing.Id!;
                uniqueId = existing.UniqueId;
            }
            else
            {
                var added = await _gateway.AddClientAsync(new AddClientRequest
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = email,
                    AddressLine1 = info.StreetAddress,
                    City = info.City,
                    State = info.State,
                    PostalCode = info.PostalCode,
                    BirthDate = MindbodyGateway.Wire(info.BirthDate),
                    MobilePhone = info.MobilePhone,
                    ReferredBy = info.ReferredBy,
                    HomeLocation = new Location { Id = info.HomeLocationId },
                    SendAccountEmails = false,
                    SendScheduleEmails = false,
                    SendPromotionalEmails = false
                }, ct);
                if (added.Status == "PartialSuccess")
                {
                    _logger.LogWarning("Studio client for {Buyer} was created with warnings: {Errors}", buyerId,
                        string.Join("; ", (added.Errors ?? []).Select(e => e.Message)));
                }
                clientId = added.Client?.Id ?? throw new StudioException(502, "The studio system did not say which client was made.", outcomeUnknown: true);
                uniqueId = added.Client.UniqueId;
            }

            claim.MindbodyClientId = clientId;
            claim.MindbodyUniqueId = uniqueId;
            claim.State = StudioClient.Active;
            claim.UpdatedUtc = DateTime.UtcNow;
            claim.Version++;
            await _db.SaveChangesAsync(CancellationToken.None);
            return clientId;
        }
        catch (StudioException ex)
        {
            if (ex.OutcomeUnknown)
            {
                try
                {
                    var found = await FindByEmail();
                    if (found is not null)
                    {
                        claim.MindbodyClientId = found.Id;
                        claim.MindbodyUniqueId = found.UniqueId;
                        claim.State = StudioClient.Active;
                        claim.UpdatedUtc = DateTime.UtcNow;
                        claim.Version++;
                        await _db.SaveChangesAsync(CancellationToken.None);
                        return found.Id!;
                    }
                }
                catch (StudioException)
                {
                    // Cannot tell: the claim stays and the next request settles it.
                    throw new StudioException(504, "We could not confirm your studio profile; please try again in a minute.", true, inner: ex);
                }
            }
            await ReleaseClientAsync(claim);
            throw;
        }
    }

    private async Task ReleaseClientAsync(StudioClient claim)
    {
        try
        {
            _db.StudioClients.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex, "Could not release the client claim for {Buyer}", claim.BuyerId);
        }
    }

    private sealed record ProfileDetails(int HomeLocationId, string? FirstName, string? LastName, string StreetAddress,
        string City, string State, string PostalCode, DateTime BirthDate, string MobilePhone, string ReferredBy);

    private static ProfileDetails ValidateProfile(StudioProfileRequest p, StudioSiteFacts facts)
    {
        var missing = new List<string>();
        void Need(string? value, string name) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }

        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        Need(p.StreetAddress, "streetAddress");
        Need(p.City, "city");
        Need(p.State, "state");
        Need(p.PostalCode, "postalCode");
        Need(p.DateOfBirth, "dateOfBirth");
        Need(p.MobilePhone, "mobilePhone");
        Need(p.ReferredBy, "referredBy");
        if (missing.Count > 0)
        {
            throw StudioException.BadRequest($"Your first booking needs your studio details: missing {string.Join(", ", missing)}.");
        }

        if (facts.Locations.All(l => l.Id != p.HomeLocationId))
        {
            throw StudioException.Unprocessable($"homeLocationId {p.HomeLocationId} is not one of the studio's locations.");
        }

        if (!DateTime.TryParseExact(p.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob > DateTime.UtcNow.Date || dob.Year < 1900)
        {
            throw StudioException.BadRequest("dateOfBirth must be a past date like 1990-04-23.");
        }

        if (p.MobilePhone!.Count(char.IsDigit) < 7)
        {
            throw StudioException.BadRequest("mobilePhone must be a phone number.");
        }

        var referral = facts.ReferralTypes.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw StudioException.Unprocessable($"referredBy must be one of: {string.Join(", ", facts.ReferralTypes)}.");

        // The studio can require more than we ask for; say so instead of letting Mindbody refuse.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation"
        };
        var unsupported = facts.RequiredClientFields.Where(f => !known.Contains(f)).ToList();
        if (unsupported.Count > 0)
        {
            throw StudioException.Unprocessable($"The studio requires {string.Join(", ", unsupported)} for new clients, which this app does not collect yet.");
        }

        return new ProfileDetails(p.HomeLocationId!.Value, Clean(p.FirstName), Clean(p.LastName), p.StreetAddress!.Trim(),
            p.City!.Trim(), p.State!.Trim(), p.PostalCode!.Trim(), dob, p.MobilePhone.Trim(), referral);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string DeriveFirstName(string? email, string buyerId)
    {
        var source = email ?? buyerId;
        var at = source.IndexOf('@');
        var name = at > 0 ? source[..at] : source;
        return name.Length > 40 ? name[..40] : name;
    }

    // =====================================================================================================
    // 4. Cancel
    // =====================================================================================================

    public Task<StudioCancelResponse> CancelClassBookingAsync(string buyerId, long bookingId, Guid correlationId, CancellationToken ct) =>
        CancelAsync(buyerId, StudioBooking.ClassKind, bookingId, correlationId,
            (row, token) => _gateway.RemoveClientFromClassAsync(row.MindbodyClientId, row.ClassId!.Value, bookingId, token),
            async (row, token) =>
            {
                var facts = await _siteCache.GetAsync(token);
                var startWall = SiteTime.ToWall(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), facts.TimeZone);
                var visits = await _gateway.GetVisitsAsync(row.MindbodyClientId, startWall.Date.AddDays(-1), startWall.Date.AddDays(1), token);
                // Gone from the visit list (or marked cancelled) means it is cancelled.
                return !visits.Any(v => v.Id == bookingId && v.LateCancelled != true);
            }, ct);

    public Task<StudioCancelResponse> CancelAppointmentBookingAsync(string buyerId, long bookingId, Guid correlationId, CancellationToken ct) =>
        CancelAsync(buyerId, StudioBooking.AppointmentKind, bookingId, correlationId,
            (row, token) => _gateway.CancelAppointmentAsync(bookingId, token),
            async (row, token) =>
            {
                var facts = await _siteCache.GetAsync(token);
                var startWall = SiteTime.ToWall(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), facts.TimeZone);
                var appointments = await _gateway.GetAppointmentsAsync(row.MindbodyClientId, startWall.Date, startWall.Date.AddDays(1), token);
                var found = appointments.FirstOrDefault(a => a.Id == bookingId);
                return found is null || IsCancelled(found.Status);
            }, ct);

    private async Task<StudioCancelResponse> CancelAsync(
        string buyerId, string kind, long bookingId, Guid correlationId,
        Func<StudioBooking, CancellationToken, Task> cancelAtMindbody,
        Func<StudioBooking, CancellationToken, Task<bool>> isCancelledAtMindbody,
        CancellationToken ct)
    {
        var response = new StudioCancelResponse(correlationId) { BookingId = bookingId };

        for (var turn = 0; turn < 80; turn++)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            // Only the caller's own booking; the same answer whether it does not exist or is someone else's.
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BuyerId == buyerId && b.Kind == kind && b.BookingId == bookingId, ct)
                ?? throw StudioException.NotFound($"Booking {bookingId} was not found.");

            if (row.State == StudioBooking.Cancelled) return response;

            if (row.State == StudioBooking.Cancelling)
            {
                if (DateTime.UtcNow - row.UpdatedUtc < StaleClaim)
                {
                    await Task.Delay(400, ct);
                    continue;
                }
                // A cancel nobody finished: did Mindbody cancel it?
                if (await isCancelledAtMindbody(row, ct))
                {
                    row.State = StudioBooking.Cancelled;
                }
                else
                {
                    row.State = StudioBooking.Booked;
                }
                row.Version++;
                row.UpdatedUtc = DateTime.UtcNow;
                await TrySaveAsync(row, ct);
                continue;
            }

            if (row.StartUtc <= DateTime.UtcNow)
            {
                throw StudioException.Conflict("That booking has already started, so it cannot be cancelled.");
            }

            // Claim the cancel: only one request moves Booked -> Cancelling.
            row.State = StudioBooking.Cancelling;
            row.Version++;
            row.UpdatedUtc = DateTime.UtcNow;
            if (!await TrySaveAsync(row, ct)) continue;

            try
            {
                await cancelAtMindbody(row, ct);
            }
            catch (StudioException ex)
            {
                bool cancelled;
                try
                {
                    cancelled = await isCancelledAtMindbody(row, ct);
                }
                catch (StudioException)
                {
                    if (ex.OutcomeUnknown)
                    {
                        // Cannot tell yet: the row stays Cancelling and the next request settles it.
                        throw new StudioException(504, "We could not confirm the cancellation; please try again in a minute.", true, inner: ex);
                    }
                    await RestoreBookedAsync(row);
                    throw;
                }

                if (!cancelled)
                {
                    await RestoreBookedAsync(row);
                    throw ex.OutcomeUnknown ? new StudioException(504, "The cancellation did not go through; please try again.", true, inner: ex) : ex;
                }
                _logger.LogWarning("Cancellation settled by reading Mindbody back after: {Message}", ex.Message);
            }

            row.State = StudioBooking.Cancelled;
            await SaveBookingAsync(row, ct);
            _logger.LogInformation("Booking cancelled: buyer {Buyer}, kind {Kind}, booking {BookingId}", buyerId, kind, bookingId);
            return response;
        }
        throw StudioException.Conflict("This booking is being changed; try again in a moment.");
    }

    private async Task RestoreBookedAsync(StudioBooking row)
    {
        row.State = StudioBooking.Booked;
        await SaveBookingAsync(row, CancellationToken.None);
    }

    // =====================================================================================================
    // 5. Trainers
    // =====================================================================================================

    public async Task<StudioTrainerListResponse> ListTrainersAsync(Guid correlationId, CancellationToken ct)
    {
        var (staff, truncated, total) = await _gateway.GetStaffAsync(ct);
        return new StudioTrainerListResponse(correlationId)
        {
            Truncated = truncated,
            TotalResults = total,
            // GetStaff also lists the system's own placeholder accounts (Autoemail, Client...): a trainer teaches.
            Trainers = staff.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).Select(s => new StudioTrainerDto
            {
                Id = s.Id,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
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
                Active = s.Active,
                ClassTeacher = s.ClassTeacher,
                AppointmentInstructor = s.AppointmentInstructor
            }).ToList()
        };
    }
}
