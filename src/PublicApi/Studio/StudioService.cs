using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features. Every write follows: claim (own database) -> Mindbody call -> record the result.</summary>
public class StudioService
{
    public const int MaxClassRangeDays = 31;
    public const int MaxSlotRangeDays = 366;
    private const int ClassLookAheadDays = 365;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InProgressWait = TimeSpan.FromSeconds(8);

    private readonly MindbodyGateway _mb;
    private readonly StudioClients _clients;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioClients clients, AppIdentityDbContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger, TimeProvider? time = null)
    {
        _mb = mb;
        _clients = clients;
        _db = db;
        _users = users;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    private async Task<T> Budgeted<T>(CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time.");
        }
    }

    // ================= Feature 1: classes =================

    public Task<StudioClassesResponse> ListClassesAsync(string? userName, string? from, string? to, CancellationToken ct) =>
        Budgeted(ct, async ct =>
        {
            var zone = await _mb.GetSiteZoneAsync(ct);
            var today = SiteTime.Today(zone, _time);
            DateTime fromDay = today, toDay;
            if (!string.IsNullOrWhiteSpace(from))
            {
                if (!SiteTime.TryParseDate(from, out fromDay)) throw new StudioException(400, "'from' must be a date such as 2026-12-31.");
            }
            if (!string.IsNullOrWhiteSpace(to))
            {
                if (!SiteTime.TryParseDate(to, out toDay)) throw new StudioException(400, "'to' must be a date such as 2026-12-31.");
            }
            else
            {
                toDay = fromDay.AddDays(7);
            }
            if (toDay < fromDay) throw new StudioException(400, "'to' must not be before 'from'.");
            if ((toDay - fromDay).TotalDays > MaxClassRangeDays - 1)
                throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");

            // A shopper who is already a studio client sees only what they can attend personally.
            string? clientId = null;
            if (!string.IsNullOrEmpty(userName))
            {
                var user = await _users.FindByNameAsync(userName);
                if (user != null)
                {
                    clientId = (await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.AppUserId == user.Id && c.State == StudioClientState.Active, ct))?.MindbodyClientId;
                }
            }

            var (items, _, complete) = await _mb.GetClassesAsync(fromDay, toDay, null, clientId, ct);
            var now = _time.GetUtcNow();
            var list = items
                .Where(c => IsAttendable(c, zone, now, admin: false, clientKnown: clientId != null))
                .Select(c => ToDto(c, zone))
                .OrderBy(c => c.StartTime)
                .ToList();
            return new StudioClassesResponse { Classes = list, Truncated = !complete, From = DateOnly.FromDateTime(fromDay), To = DateOnly.FromDateTime(toDay) };
        });

    private static bool IsAttendable(Class c, TimeZoneInfo zone, DateTimeOffset now, bool admin, bool clientKnown)
    {
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) return false;
        if (c.IsCanceled == true) return false;
        if (SiteTime.FromMindbody(c.StartDateTime.Value, zone) <= now) return false;
        if (!admin)
        {
            if (c.Active == false) return false;
            if (clientKnown && c.IsAvailable == false) return false;
        }
        return SpotsLeft(c, admin) is null or > 0;
    }

    private static int? SpotsLeft(Class c, bool admin)
    {
        int? left = null;
        if (c.MaxCapacity is > 0) left = c.MaxCapacity.Value - (c.TotalBooked ?? 0);
        if (!admin && c.WebCapacity is > 0)
        {
            var web = c.WebCapacity.Value - (c.WebBooked ?? 0);
            left = left.HasValue ? Math.Min(left.Value, web) : web;
        }
        return left.HasValue ? Math.Max(left.Value, 0) : null;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = c.ClassDescription?.Description,
        StartTime = SiteTime.FromMindbody(c.StartDateTime!.Value, zone),
        EndTime = SiteTime.FromMindbody(c.EndDateTime!.Value, zone),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = SpotsLeft(c, admin: false),
    };

    // ================= Feature 2: session times =================

    public Task<StudioSlotsResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct) =>
        Budgeted(ct, async ct =>
        {
            if (sessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
            if (!SiteTime.TryParseDate(from, out var fromDay)) throw new StudioException(400, "'from' is required and must be a date such as 2026-12-31.");
            if (!SiteTime.TryParseDate(to, out var toDay)) throw new StudioException(400, "'to' is required and must be a date such as 2026-12-31.");
            if (toDay < fromDay) throw new StudioException(400, "'to' must not be before 'from'.");
            if ((toDay - fromDay).TotalDays > MaxSlotRangeDays - 1)
                throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");

            var sessionType = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
            var zone = await _mb.GetSiteZoneAsync(ct);
            var length = sessionType.DefaultTimeLength;
            if (length is null or <= 0)
                throw new StudioException(409, $"The session type '{sessionType.Name}' has no length, so no end times can be given.");

            var starts = (await _mb.GetSessionStartTimesAsync(sessionTypeId.Value, ct))
                .Select(s => TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) ? (TimeSpan?)t : null)
                .Where(t => t.HasValue).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

            var slots = new List<StudioSlotDto>();
            for (var day = fromDay.Date; day <= toDay.Date; day = day.AddDays(1))
            {
                foreach (var t in starts)
                {
                    var wall = day + t;
                    if (zone.IsInvalidTime(wall)) continue;
                    var start = SiteTime.ToOffset(wall, zone);
                    slots.Add(new StudioSlotDto { StartTime = start, EndTime = start.AddMinutes(length.Value) });
                }
            }
            return new StudioSlotsResponse
            {
                SessionTypeId = sessionTypeId.Value,
                SessionTypeName = sessionType.Name,
                Slots = slots,
                From = DateOnly.FromDateTime(fromDay),
                To = DateOnly.FromDateTime(toDay),
            };
        });

    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        var t = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (t == null || !(t.Type != null && t.Type.Is("Appointment")))
            throw new StudioException(404, $"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
        return t;
    }

    // ================= Feature 3: book =================

    private async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrEmpty(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(401, "The signed-in user is not known.");
    }

    public async Task<(StudioBookingDto Booking, bool Created)> BookClassAsync(string? userName, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
        var user = await RequireUserAsync(userName);
        var profile = request.Profile ?? request;
        var client = await Budgeted(ct, c => _clients.EnsureAsync(user, profile, c));
        return await BookClassCoreAsync(user, client, request.ClassId.Value, admin: false, bookedBy: null, ct);
    }

    public async Task<(StudioBookingDto Booking, bool Created)> BookClassForShopperAsync(string? adminName, AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' is required.");
        if (request.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
        var shopper = await _users.FindByNameAsync(request.Shopper)
            ?? await _users.FindByEmailAsync(request.Shopper)
            ?? await _users.FindByIdAsync(request.Shopper)
            ?? throw new StudioException(404, $"Shopper '{request.Shopper}' was not found.");
        var client = await Budgeted(ct, c => _clients.GetActiveAsync(shopper, c))
            ?? throw new StudioException(409, "The shopper has no studio profile yet: they must make their first booking themselves.");
        return await BookClassCoreAsync(shopper, client, request.ClassId.Value, admin: true, bookedBy: adminName, ct);
    }

    private async Task<(StudioBookingDto, bool)> BookClassCoreAsync(ApplicationUser user, StudioClient client, int classId, bool admin, string? bookedBy, CancellationToken ct)
    {
        // A repeat of a request that already went through gets its earlier answer, whatever the class looks like now.
        var earlier = await FindLiveBookingAsync(user.Id, StudioBookingKind.Class, classId.ToString(CultureInfo.InvariantCulture), ct);
        if (earlier != null) return await ResolveRepeatAsync(earlier, client, ct);

        var (cls, zone) = await Budgeted(ct, async c =>
        {
            var z = await _mb.GetSiteZoneAsync(c);
            var today = SiteTime.Today(z, _time);
            var (items, _, complete) = await _mb.GetClassesAsync(today, today.AddDays(ClassLookAheadDays), [classId], client.MindbodyClientId, c, maxPages: 2);
            var found = items.FirstOrDefault(x => x.Id == classId);
            if (found == null)
                throw new StudioException(complete ? 404 : 502, complete
                    ? $"Class {classId} is not in the studio's timetable."
                    : "The studio's timetable could not be read completely.");
            return (found, z);
        });

        if (cls.IsCanceled == true) throw new StudioException(409, "This class has been cancelled.");
        if (cls.StartDateTime == null || cls.EndDateTime == null) throw new StudioException(502, "The studio gave no times for this class.");
        var start = SiteTime.FromMindbody(cls.StartDateTime.Value, zone);
        var end = SiteTime.FromMindbody(cls.EndDateTime.Value, zone);
        if (start <= _time.GetUtcNow()) throw new StudioException(409, "This class has already started.");
        if (!admin && cls.Active == false) throw new StudioException(409, "This class is not open for booking.");
        if (SpotsLeft(cls, admin) is 0) throw new StudioException(409, "This class is full.");

        var (row, owned) = await ClaimBookingAsync(user.Id, StudioBookingKind.Class, classId.ToString(CultureInfo.InvariantCulture), bookedBy, ct, r =>
        {
            r.ClassId = classId;
            r.StartTime = start;
            r.EndTime = end;
            r.MindbodyClientId = client.MindbodyClientId;
        });

        if (!owned) return await ResolveRepeatAsync(row, client, ct);

        try
        {
            var response = await _mb.AddClientToClassAsync(client.MindbodyClientId!, classId);
            row.VisitId = response.Visit?.Id;
            await SetStateAsync(row, StudioBookingState.Confirmed);
            _logger.LogInformation("Booked class {ClassId} for user {UserId} (booking {BookingId})", classId, user.Id, row.Id);
            return (ToDto(row), true);
        }
        catch (StudioException)
        {
            await SetStateAsync(row, StudioBookingState.Failed);
            throw;
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            _logger.LogError(ex, "Outcome of booking class {ClassId} for user {UserId} is unknown; settling", classId, user.Id);
            return await SettleClassBookingAsync(row, client, ct);
        }
    }

    public async Task<(StudioBookingDto Booking, bool Created)> BookAppointmentAsync(string? userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (request.LocationId is null or <= 0) throw new StudioException(400, "'locationId' is required.");
        if (string.IsNullOrWhiteSpace(request.StartTime)) throw new StudioException(400, "'startTime' is required.");
        var user = await RequireUserAsync(userName);
        var profile = request.Profile ?? request;
        var client = await Budgeted(ct, c => _clients.EnsureAsync(user, profile, c));

        var zone = await Budgeted(ct, c => _mb.GetSiteZoneAsync(c));
        if (!SiteTime.TryParseInstant(request.StartTime, zone, out var requestedStart))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time such as 2026-12-31T09:30:00-08:00.");
        var key = string.Join("|", request.SessionTypeId, requestedStart.UtcDateTime.ToString("yyyyMMddTHHmm", CultureInfo.InvariantCulture), request.LocationId);

        // A repeat of a request that already went through gets its earlier answer.
        var earlier = await FindLiveBookingAsync(user.Id, StudioBookingKind.Appointment, key, ct);
        if (earlier != null) return await ResolveRepeatAsync(earlier, client, ct, request.SessionTypeId, request.LocationId, request.StaffId);

        var plan = await Budgeted(ct, async c =>
        {
            var sessionType = await RequireAppointmentTypeAsync(request.SessionTypeId.Value, c);
            var start = requestedStart;
            if (start <= _time.GetUtcNow()) throw new StudioException(409, "That time has already passed.");

            var locations = await _mb.GetLocationsAsync(c);
            if (locations.All(l => l.Id != request.LocationId))
                throw new StudioException(400, $"Location {request.LocationId} is not one of the studio's locations.");

            var grid = (await _mb.GetSessionStartTimesAsync(request.SessionTypeId.Value, c))
                .Select(s => TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) ? (TimeSpan?)t : null);
            if (!grid.Contains(start.DateTime.TimeOfDay))
                throw new StudioException(400, "That is not a time a session of this type can start.");

            var day = SiteTime.ToOffset(start.DateTime.Date, zone);
            var availabilities = await _mb.GetBookableItemsAsync(request.SessionTypeId.Value, request.LocationId.Value, day, day.AddDays(1), request.StaffId, c);
            var length = sessionType.DefaultTimeLength;
            var candidates = new List<long>();
            foreach (var a in availabilities)
            {
                if (a.StartDateTime == null || a.Staff?.Id == null) continue;
                if (request.StaffId.HasValue && a.Staff.Id != request.StaffId) continue;
                var from = SiteTime.FromMindbody(a.StartDateTime.Value, zone);
                var lastStart = a.BookableEndDateTime.HasValue
                    ? SiteTime.FromMindbody(a.BookableEndDateTime.Value, zone)
                    : a.EndDateTime.HasValue ? SiteTime.FromMindbody(a.EndDateTime.Value, zone).AddMinutes(-(length ?? 0)) : from;
                if (from <= start && start <= lastStart && !candidates.Contains(a.Staff.Id.Value)) candidates.Add(a.Staff.Id.Value);
            }
            if (candidates.Count == 0) throw new StudioException(409, "No trainer is free at that time.");
            return (sessionType, start, staffIds: candidates);
        });

        var end = plan.sessionType.DefaultTimeLength is > 0 ? plan.start.AddMinutes(plan.sessionType.DefaultTimeLength.Value) : (DateTimeOffset?)null;
        var (row, owned) = await ClaimBookingAsync(user.Id, StudioBookingKind.Appointment, key, null, ct, r =>
        {
            r.StartTime = plan.start;
            r.EndTime = end;
            r.MindbodyClientId = client.MindbodyClientId;
        });
        var sessionTypeId = request.SessionTypeId.Value;
        var locationId = request.LocationId.Value;
        if (!owned) return await ResolveRepeatAsync(row, client, ct, sessionTypeId, locationId, plan.staffIds[0]);

        // The first free trainer: a trainer the studio refuses (a definite no, nothing was written) is skipped.
        StudioException? refusal = null;
        foreach (var staffId in plan.staffIds)
        {
            try
            {
                var response = await _mb.AddAppointmentAsync(new AddAppointmentRequest
                {
                    ClientId = client.MindbodyClientId!,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    StaffId = staffId,
                    StaffRequested = request.StaffId.HasValue,
                    StartDateTime = plan.start,
                    EndDateTime = end,
                    ApplyPayment = false,
                    SendEmail = false,
                    PartnerExternalId = row.Id,
                });
                row.AppointmentId = response.Appointment?.Id;
                await SetStateAsync(row, StudioBookingState.Confirmed);
                _logger.LogInformation("Booked session type {SessionTypeId} for user {UserId} (booking {BookingId})", sessionTypeId, user.Id, row.Id);
                return (ToDto(row, sessionTypeId, locationId, staffId), true);
            }
            catch (StudioException ex) when (ex.StatusCode is 400 or 404 or 409 or 422)
            {
                refusal = ex;
            }
            catch (StudioException)
            {
                await SetStateAsync(row, StudioBookingState.Failed);
                throw;
            }
            catch (MindbodyUnknownOutcomeException ex)
            {
                _logger.LogError(ex, "Outcome of booking a session for user {UserId} is unknown; settling", user.Id);
                return await SettleAppointmentBookingAsync(row, client, sessionTypeId, locationId, staffId, ct);
            }
        }
        await SetStateAsync(row, StudioBookingState.Failed);
        throw new StudioException(409, "No trainer is free at that time: " + refusal!.Message, refusal);
    }

    // ================= claims on bookings =================

    private async Task<StudioBooking?> FindLiveBookingAsync(string userId, string kind, string key, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.AppUserId == userId && b.Kind == kind && b.TargetKey == key, ct);
        if (row == null) return null;
        if (row.State is StudioBookingState.Confirmed or StudioBookingState.Pending or StudioBookingState.Cancelling) return row;
        return null; // a finished or failed attempt: the claim step takes it over
    }

    /// <summary>Inserts the claim row first. The primary key refuses a second claim for the same thing.</summary>
    private async Task<(StudioBooking Row, bool Owned)> ClaimBookingAsync(string userId, string kind, string key, string? bookedBy,
        CancellationToken ct, Action<StudioBooking> init)
    {
        var now = _time.GetUtcNow();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.AppUserId == userId && b.Kind == kind && b.TargetKey == key, ct);
            if (existing == null)
            {
                var row = new StudioBooking { AppUserId = userId, Kind = kind, TargetKey = key, BookedBy = bookedBy, CreatedAt = now, UpdatedAt = now };
                init(row);
                _db.StudioBookings.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (row, true);
                }
                catch (Exception ex) when (StudioClients.IsDuplicateKey(ex))
                {
                    // The primary key refused a second claim: another request got there first.
                    _db.Entry(row).State = EntityState.Detached;
                    continue;
                }
            }

            if (existing.State is StudioBookingState.Failed or StudioBookingState.Cancelled)
            {
                // Take it over: the store lets only one writer holding the current version succeed.
                existing.State = StudioBookingState.Pending;
                existing.Version = Guid.NewGuid();
                existing.UpdatedAt = now;
                existing.BookedBy = bookedBy;
                existing.VisitId = null;
                existing.AppointmentId = null;
                init(existing);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (existing, true);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await _db.Entry(existing).ReloadAsync(ct);
                }
            }
            return (existing, false);
        }
        throw new StudioException(409, "This booking is being changed by another request; please try again.");
    }

    private async Task SetStateAsync(StudioBooking row, string state)
    {
        row.State = state;
        row.Version = Guid.NewGuid();
        row.UpdatedAt = _time.GetUtcNow();
        // The owner finishes its own claim: it must not be abandoned by a caller that has gone away.
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>A repeat of a request (the app retries when it hears nothing): answer it with the earlier outcome.</summary>
    private async Task<(StudioBookingDto, bool)> ResolveRepeatAsync(StudioBooking row, StudioClient client, CancellationToken ct,
        int? sessionTypeId = null, int? locationId = null, long? staffId = null)
    {
        var deadline = _time.GetUtcNow() + InProgressWait;
        while (row.State == StudioBookingState.Pending && _time.GetUtcNow() < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(300, ct);
            await _db.Entry(row).ReloadAsync(ct);
        }

        if (row.State == StudioBookingState.Confirmed) return (ToDto(row, sessionTypeId, locationId, staffId), false);
        if (row.State == StudioBookingState.Pending)
        {
            // Nobody finished it: find out what the studio holds.
            return row.Kind == StudioBookingKind.Class
                ? await SettleClassBookingAsync(row, client, ct)
                : await SettleAppointmentBookingAsync(row, client, sessionTypeId, locationId, staffId, ct);
        }
        throw new StudioException(409, row.State == StudioBookingState.Cancelling
            ? "This booking is being cancelled."
            : "This booking could not be completed; please try again.");
    }

    private async Task<(StudioBookingDto, bool)> SettleClassBookingAsync(StudioBooking row, StudioClient client, CancellationToken ct)
    {
        List<Visit> visits;
        try
        {
            visits = await Budgeted(CancellationToken.None, c => _mb.GetClientVisitsAsync(client.MindbodyClientId!, row.StartTime!.Value.AddDays(-1), row.StartTime!.Value.AddDays(1), c));
        }
        catch (StudioException ex)
        {
            _logger.LogError(ex, "Could not settle booking {BookingId}; it stays pending", row.Id);
            return (ToDto(row), false); // 202: the same request again settles it
        }
        var visit = visits.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true && v.Action?.Is("Removed") != true);
        if (visit != null)
        {
            row.VisitId = visit.Id;
            await SetStateAsync(row, StudioBookingState.Confirmed);
            return (ToDto(row), false);
        }
        await SetStateAsync(row, StudioBookingState.Failed);
        throw new StudioException(502, "The studio system did not confirm the booking; please try again.");
    }

    private async Task<(StudioBookingDto, bool)> SettleAppointmentBookingAsync(StudioBooking row, StudioClient client,
        int? sessionTypeId, int? locationId, long? staffId, CancellationToken ct)
    {
        List<Appointment> found;
        try
        {
            found = await Budgeted(CancellationToken.None, c => _mb.GetClientAppointmentsAsync(client.MindbodyClientId!, row.StartTime!.Value.AddDays(-1), row.StartTime!.Value.AddDays(1), c));
        }
        catch (StudioException ex)
        {
            _logger.LogError(ex, "Could not settle booking {BookingId}; it stays pending", row.Id);
            return (ToDto(row, sessionTypeId, locationId, staffId), false);
        }
        var appt = found.FirstOrDefault(a => a.PartnerExternalId == row.Id && a.Status != MindbodyPublicApi.Models.Enums.Status.Cancelled && a.Status != MindbodyPublicApi.Models.Enums.Status.LateCancelled);
        if (appt != null)
        {
            row.AppointmentId = appt.Id;
            await SetStateAsync(row, StudioBookingState.Confirmed);
            return (ToDto(row, sessionTypeId, locationId, staffId), false);
        }
        await SetStateAsync(row, StudioBookingState.Failed);
        throw new StudioException(502, "The studio system did not confirm the booking; please try again.");
    }

    private static StudioBookingDto ToDto(StudioBooking row, int? sessionTypeId = null, int? locationId = null, long? staffId = null) => new()
    {
        BookingId = row.Id,
        Kind = row.Kind,
        State = row.State == StudioBookingState.Confirmed ? "Confirmed" : "Pending",
        ClassId = row.ClassId,
        SessionTypeId = sessionTypeId,
        LocationId = locationId,
        StaffId = staffId,
        StartTime = row.StartTime,
        EndTime = row.EndTime,
    };

    // ================= Feature 4: cancel =================

    public async Task CancelClassBookingAsync(string? userName, string bookingId, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var (row, client) = await LoadOwnBookingAsync(user, bookingId, StudioBookingKind.Class, ct);
        if (await BeginCancelAsync(row, ct)) return;

        try
        {
            await _mb.RemoveClientFromClassAsync(client.MindbodyClientId!, row.ClassId!.Value, row.VisitId);
            await SetStateAsync(row, StudioBookingState.Cancelled);
        }
        catch (StudioException)
        {
            await SetStateAsync(row, StudioBookingState.Confirmed);
            throw;
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            _logger.LogError(ex, "Outcome of cancelling booking {BookingId} is unknown; settling", row.Id);
            List<Visit> visits;
            try
            {
                visits = await Budgeted(CancellationToken.None, c => _mb.GetClientVisitsAsync(client.MindbodyClientId!, row.StartTime!.Value.AddDays(-1), row.StartTime!.Value.AddDays(1), c));
            }
            catch (StudioException)
            {
                return; // stays Cancelling; the same request again settles it
            }
            var stillBooked = visits.Any(v => v.ClassId == row.ClassId && v.LateCancelled != true && v.Action?.Is("Removed") != true);
            if (stillBooked)
            {
                await SetStateAsync(row, StudioBookingState.Confirmed);
                throw new StudioException(502, "The studio system did not confirm the cancellation; please try again.");
            }
            await SetStateAsync(row, StudioBookingState.Cancelled);
        }
    }

    public async Task CancelAppointmentBookingAsync(string? userName, string bookingId, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var (row, client) = await LoadOwnBookingAsync(user, bookingId, StudioBookingKind.Appointment, ct);
        if (row.AppointmentId == null) throw new StudioException(409, "This booking has not been confirmed by the studio yet.");
        if (await BeginCancelAsync(row, ct)) return;

        try
        {
            await _mb.CancelAppointmentAsync(row.AppointmentId.Value);
            await SetStateAsync(row, StudioBookingState.Cancelled);
        }
        catch (StudioException)
        {
            await SetStateAsync(row, StudioBookingState.Confirmed);
            throw;
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            _logger.LogError(ex, "Outcome of cancelling booking {BookingId} is unknown; settling", row.Id);
            List<Appointment> found;
            try
            {
                found = await Budgeted(CancellationToken.None, c => _mb.GetClientAppointmentsAsync(client.MindbodyClientId!, row.StartTime!.Value.AddDays(-1), row.StartTime!.Value.AddDays(1), c));
            }
            catch (StudioException)
            {
                return;
            }
            var appt = found.FirstOrDefault(a => a.Id == row.AppointmentId);
            if (appt != null && appt.Status != MindbodyPublicApi.Models.Enums.Status.Cancelled && appt.Status != MindbodyPublicApi.Models.Enums.Status.LateCancelled)
            {
                await SetStateAsync(row, StudioBookingState.Confirmed);
                throw new StudioException(502, "The studio system did not confirm the cancellation; please try again.");
            }
            await SetStateAsync(row, StudioBookingState.Cancelled);
        }
    }

    private async Task<(StudioBooking Row, StudioClient Client)> LoadOwnBookingAsync(ApplicationUser user, string bookingId, string kind, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == bookingId && b.AppUserId == user.Id && b.Kind == kind, ct);
        if (row == null || row.State == StudioBookingState.Failed) throw new StudioException(404, "Booking not found.");
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.AppUserId == user.Id && c.State == StudioClientState.Active, ct)
            ?? throw new StudioException(404, "Booking not found.");
        return (row, client);
    }

    /// <summary>Confirmed -> Cancelling, refused by the store for a second caller. Returns true when there is nothing left to do.</summary>
    private async Task<bool> BeginCancelAsync(StudioBooking row, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (row.State == StudioBookingState.Cancelled) return true; // a repeat of a cancel that went through
            if (row.State == StudioBookingState.Pending) throw new StudioException(409, "This booking is still being confirmed.");
            if (row.State == StudioBookingState.Cancelling)
            {
                var deadline = _time.GetUtcNow() + InProgressWait;
                while (row.State == StudioBookingState.Cancelling && _time.GetUtcNow() < deadline && !ct.IsCancellationRequested)
                {
                    await Task.Delay(300, ct);
                    await _db.Entry(row).ReloadAsync(ct);
                }
                if (row.State == StudioBookingState.Cancelled) return true;
                if (row.State == StudioBookingState.Cancelling) throw new StudioException(409, "This booking is being cancelled; please try again shortly.");
                continue; // back to Confirmed: take it
            }
            if (row.StartTime <= _time.GetUtcNow()) throw new StudioException(409, "This booking has already started and can no longer be cancelled.");
            row.State = StudioBookingState.Cancelling;
            row.Version = Guid.NewGuid();
            row.UpdatedAt = _time.GetUtcNow();
            try
            {
                await _db.SaveChangesAsync(ct);
                return false;
            }
            catch (DbUpdateConcurrencyException)
            {
                await _db.Entry(row).ReloadAsync(ct);
            }
        }
        throw new StudioException(409, "This booking is being changed; please try again shortly.");
    }

    // ================= Feature 5: trainers =================

    public Task<StudioTrainersResponse> ListTrainersAsync(CancellationToken ct) =>
        Budgeted(ct, async ct =>
        {
            var (staff, _) = await _mb.GetAllStaffAsync(ct);
            var trainers = staff
                .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
                .OrderBy(s => s.LastName).ThenBy(s => s.FirstName)
                .Select(s => new StudioTrainerDto
                {
                    Id = s.Id,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    Name = s.Name,
                    DisplayName = s.DisplayName,
                    Active = s.Active == true,
                    AppointmentInstructor = s.AppointmentInstructor == true,
                    ClassTeacher = s.ClassTeacher == true,
                    Bio = s.Bio,
                    ImageUrl = s.ImageUrl,
                    Email = s.Email,
                    HomePhone = s.HomePhone,
                    MobilePhone = s.MobilePhone,
                    WorkPhone = s.WorkPhone,
                    Address = s.Address,
                    City = s.City,
                    State = s.State,
                    PostalCode = s.PostalCode,
                    Country = s.Country,
                }).ToList();
            return new StudioTrainersResponse { Trainers = trainers, Total = trainers.Count };
        });
}
