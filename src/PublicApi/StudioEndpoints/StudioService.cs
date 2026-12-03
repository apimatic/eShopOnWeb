using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio features on top of Mindbody. Every write is: claim (a row in our own store, refused by its primary key
/// for a second request) -> Mindbody call -> record the result on the claim. A repeated request waits for the
/// first one to settle and gets the first one's answer.
/// </summary>
public class StudioService
{
    public const int MaxRangeDays = 31;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150);

    private readonly MindbodyGateway _gw;
    private readonly StudioReference _ref;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;
    private CancellationToken _callerAborted;

    public StudioService(MindbodyGateway gw, StudioReference reference, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _ref = reference;
        _db = db;
        _users = users;
        _logger = logger;
    }

    public static string NormaliseKey(string name) => name.Trim().ToUpperInvariant();

    /// <summary>The same reference for the same shopper, so the client can always be looked up again.</summary>
    internal static string ClientRef(string shopperKey) =>
        "es" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shopperKey)))[..14].ToLowerInvariant();

    /// <summary>One budget for everything one request does on Mindbody.</summary>
    private async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        _callerAborted = requestAborted;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(MindbodyGateway.Budget);
        try
        {
            return await body(budget.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(503, "studio-unavailable", "The studio system did not answer in time.");
        }
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            var zone = await _ref.GetZoneAsync(ct);
            var today = DateOnly.FromDateTime(SiteTime.NowWall(zone));
            var start = from ?? today;
            var end = to ?? (from.HasValue ? start.AddDays(7) : today.AddDays(7));
            if (end < start) throw new StudioException(400, "invalid-range", "'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays)
                throw new StudioException(400, "range-too-large", $"At most {MaxRangeDays} days per request.");

            // Mindbody compares the date only and sends no offset: ask for a wider window, then cut by site date.
            var asked0 = new DateTimeOffset(start.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var asked1 = new DateTimeOffset(end.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var (items, partial, _) = await StudioReference.WalkAsync(async offset =>
            {
                var r = await _gw.CallAsync(auth => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token,
                    RequestStartDateTime = asked0, RequestEndDateTime = asked1,
                    RequestHideCanceledClasses = true, RequestSchedulingWindow = true,
                    RequestLimit = StudioReference.PageSize, RequestOffset = offset,
                }, null, ct), false, ct);
                return ((IReadOnlyList<Class>)(r.Classes ?? []), r.PaginationResponse?.TotalResults);
            });

            var nowWall = SiteTime.NowWall(zone);
            var result = items
                .Where(c => c.StartDateTime.HasValue && c.EndDateTime.HasValue && c.Id.HasValue)
                .Where(c =>
                {
                    var d = DateOnly.FromDateTime(c.StartDateTime!.Value.DateTime);
                    return d >= start && d <= end;
                })
                .Where(c => IsAttendable(c, nowWall))
                .OrderBy(c => c.StartDateTime!.Value.DateTime)
                .Select(c => ToClassDto(c, zone))
                .ToList();

            DateOnly? continueFrom = null;
            if (partial && items.Count > 0)
            {
                var last = items.Where(c => c.StartDateTime.HasValue).Max(c => c.StartDateTime!.Value.DateTime);
                continueFrom = DateOnly.FromDateTime(last);
            }
            return new StudioClassListDto(result, partial, continueFrom);
        });

    /// <summary>A class a shopper can attend: on the timetable, not cancelled, not started, bookable online, with room.</summary>
    private static bool IsAttendable(Class c, DateTime nowWall)
    {
        if (c.Active == false || c.IsCanceled == true) return false;
        if (c.StartDateTime!.Value.DateTime <= nowWall) return false;
        if (c.WebCapacity is <= 0) return false;
        if (c.WebCapacity.HasValue && c.WebBooked.HasValue && c.WebBooked >= c.WebCapacity) return false;
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked >= c.MaxCapacity) return false;
        return true;
    }

    private static StudioClassDto ToClassDto(Class c, TimeZoneInfo zone)
    {
        int? left = null;
        if (c.WebCapacity.HasValue && c.WebBooked.HasValue) left = c.WebCapacity - c.WebBooked;
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue)
        {
            var other = c.MaxCapacity - c.TotalBooked;
            left = left.HasValue ? Math.Min(left.Value, other.Value) : other;
        }
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
            SiteTime.FromWall(c.StartDateTime!.Value.DateTime, zone), SiteTime.FromWall(c.EndDateTime!.Value.DateTime, zone),
            c.Location is null ? null : new StudioLocationDto(c.Location.Id, c.Location.Name),
            c.Staff is null ? null : new StudioTrainerDto(c.Staff.Id, c.Staff.DisplayName ?? c.Staff.Name ?? c.Staff.FirstName),
            left is null ? null : Math.Max(0, left.Value));
    }

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            if (to < from) throw new StudioException(400, "invalid-range", "'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber + 1 > MaxRangeDays)
                throw new StudioException(400, "range-too-large", $"At most {MaxRangeDays} days per request.");

            var type = await GetAppointmentTypeAsync(sessionTypeId, ct);
            var zone = await _ref.GetZoneAsync(ct);
            var times = await GetGridAsync(sessionTypeId, ct);
            var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;
            var now = DateTimeOffset.UtcNow;

            var slots = new List<StudioSlotDto>();
            for (var day = from; day <= to; day = day.AddDays(1))
                foreach (var t in times)
                {
                    var start = SiteTime.FromWall(day.ToDateTime(TimeOnly.FromTimeSpan(t)), zone);
                    if (start <= now) continue;
                    var end = TimeZoneInfo.ConvertTime(start.AddMinutes(minutes), zone);
                    slots.Add(new StudioSlotDto(start, end));
                }
            return new StudioSlotListDto(sessionTypeId, slots);
        });

    private async Task<SessionType> GetAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _ref.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId &&
            string.Equals(t.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase));
        return type ?? throw new StudioException(404, "unknown-session-type", "That is not a one-to-one session type the studio offers online.");
    }

    /// <summary>The times of day a session of this type can start, trainer free or not.</summary>
    private async Task<List<TimeSpan>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(auth => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = auth.SiteId, Authorization = auth.Token, RequestSessionTypeIds = [sessionTypeId],
        }, null, ct), false, ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var result = new List<TimeSpan>();
        foreach (var s in raw)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                result.Add(ts);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                result.Add(dt.TimeOfDay);
            else
                throw new StudioException(502, "studio-unavailable", "The studio sent session times in a format the app does not know.");
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioTrainerListDto> ListTrainersAsync(bool includeInactive, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            int? total = null;
            var (items, partial, next) = await StudioReference.WalkAsync(async offset =>
            {
                var r = await _gw.CallAsync(auth => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token, RequestIncludeInactive = includeInactive,
                    RequestLimit = StudioReference.PageSize, RequestOffset = offset,
                }, null, ct), false, ct);
                total = r.PaginationResponse?.TotalResults;
                return ((IReadOnlyList<Staff>)(r.StaffMembers ?? []), total);
            });

            // Mindbody silently returns only the public subset when the staff login may not view contact details.
            var anyContact = items.Any(s => s.Email != null || s.HomePhone != null || s.MobilePhone != null ||
                                            s.WorkPhone != null || s.Address != null);
            if (items.Count > 0 && !anyContact)
                throw new StudioException(502, "staff-contact-details-unavailable",
                    "The studio login the app uses may not view trainers' contact details.");

            var dtos = items.Select(s => new StudioTrainerDetailDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name,
                s.Bio, s.ImageUrl, s.Active, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State,
                s.PostalCode, s.Country, s.IsMale)).ToList();
            return new StudioTrainerListDto(dtos, total, partial, partial ? next : null);
        });

    // ------------------------------------------------------------------ 3/6. book a class

    public Task<StudioBookingDto> BookClassAsync(string shopperName, bool admin, int classId, ClientProfileRequest? profile,
        CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            var user = await _users.FindByNameAsync(shopperName)
                       ?? throw new StudioException(404, "unknown-shopper", "There is no such shopper.");
            var key = NormaliseKey(user.UserName!);
            var zone = await _ref.GetZoneAsync(ct);

            var (row, owner, wasCancelled) = await AcquireAsync(key, StudioBooking.KindClass, classId.ToString(CultureInfo.InvariantCulture),
                classId, async () =>
                {
                    var c = await ReadClassAsync(classId, admin, ct);
                    var start = SiteTime.FromWall(c.StartDateTime!.Value.DateTime, zone);
                    var end = SiteTime.FromWall(c.EndDateTime!.Value.DateTime, zone);
                    return new BookingFacts(start.UtcDateTime, end.UtcDateTime, c.Staff?.Id, c.Location?.Id);
                }, ct);
            if (!owner) return ToDto(row, zone);

            return await OwnerBookAsync(row, wasCancelled, zone, async clientId =>
            {
                var r = await WriteAsync(auth => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId, ClassId = classId, Waitlist = false, SendEmail = false, BookAsDropIn = true,
                    },
                }, MindbodyGateway.NoRetry, ct), ct);
                var visit = r.Visit;
                if (visit?.WaitlistEntryId != null || visit is null)
                    throw new StudioException(409, "class-full", "The class has no free place.");
                return visit.Id;
            }, user, profile, ct);
        });

    private async Task<Class> ReadClassAsync(int classId, bool admin, CancellationToken ct)
    {
        var zone = await _ref.GetZoneAsync(ct);
        var nowWall = SiteTime.NowWall(zone);
        var r = await _gw.CallAsync(auth => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = auth.SiteId, Authorization = auth.Token, RequestClassIds = [classId],
            RequestStartDateTime = new DateTimeOffset(nowWall.Date.AddDays(-1), TimeSpan.Zero),
            RequestEndDateTime = new DateTimeOffset(nowWall.Date.AddDays(400), TimeSpan.Zero),
            RequestHideCanceledClasses = false,
            // a shopper only sees classes inside the scheduling window; an administrator sees the whole timetable
            RequestSchedulingWindow = admin ? null : true,
            RequestLimit = 5,
        }, null, ct), false, ct);
        var c = r.Classes?.FirstOrDefault(x => x.Id == classId && x.StartDateTime.HasValue && x.EndDateTime.HasValue);
        if (c is null) throw new StudioException(404, "unknown-class", "There is no such class on the timetable.");
        if (admin)
        {
            if (c.IsCanceled == true) throw new StudioException(409, "class-cancelled", "The class is cancelled.");
            if (c.MaxCapacity.HasValue && c.TotalBooked >= c.MaxCapacity)
                throw new StudioException(409, "class-full", "The class has no free place.");
        }
        else if (!IsAttendable(c, nowWall))
            throw new StudioException(409, "class-not-available", "The class cannot be booked.");
        return c;
    }

    // ------------------------------------------------------------------ 3. book a one-to-one session

    public Task<StudioBookingDto> BookAppointmentAsync(string shopperName, AppointmentBookingBody body, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            if (body.StartTime is null) throw new StudioException(400, "start-time-required", "startTime is required.");
            var user = await _users.FindByNameAsync(shopperName)
                       ?? throw new StudioException(404, "unknown-shopper", "There is no such shopper.");
            var key = NormaliseKey(user.UserName!);
            var zone = await _ref.GetZoneAsync(ct);
            var wall = SiteTime.ToWall(body.StartTime.Value, zone);
            var startUtc = SiteTime.FromWall(wall, zone).UtcDateTime;
            var targetKey = $"{body.SessionTypeId}:{startUtc:yyyyMMddTHHmm}";

            var (row, owner, wasCancelled) = await AcquireAsync(key, StudioBooking.KindAppointment, targetKey, body.SessionTypeId,
                () => ValidateAppointmentAsync(body, wall, zone, ct), ct);
            if (!owner) return ToDto(row, zone);

            return await OwnerBookAsync(row, wasCancelled, zone, async clientId =>
            {
                var r = await WriteAsync(auth => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId, LocationId = row.LocationId!.Value, SessionTypeId = body.SessionTypeId,
                        StaffId = row.StaffId,
                        // Mindbody reads a request-body time as the site's wall clock when it carries +00:00 (any other
                        // offset is converted before it is read), so the wall clock is sent with a zero offset.
                        StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                        EndDateTime = new DateTimeOffset(SiteTime.ToWall(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc, DateTimeKind.Utc)), zone), TimeSpan.Zero),
                        SendEmail = false,
                    },
                }, MindbodyGateway.NoRetry, ct), ct);
                return r.Appointment?.Id ?? throw new StudioException(502, "studio-unavailable", "Mindbody did not return the appointment.");
            }, user, body.Profile, ct);
        });

    private async Task<BookingFacts> ValidateAppointmentAsync(AppointmentBookingBody body, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        if (wall <= SiteTime.NowWall(zone)) throw new StudioException(422, "start-in-the-past", "That time has passed.");
        var type = await GetAppointmentTypeAsync(body.SessionTypeId, ct);
        if (type.ResourceRequired == true)
            throw new StudioException(422, "resource-required", "This session type needs a room or resource, which the app cannot choose.");

        var grid = await GetGridAsync(body.SessionTypeId, ct);
        if (!grid.Contains(new TimeSpan(wall.TimeOfDay.Hours, wall.TimeOfDay.Minutes, wall.TimeOfDay.Seconds)))
            throw new StudioException(422, "not-a-session-start-time", "Sessions of this type cannot start at that time.");

        // Mindbody converts an instant it receives to site time when the instant is UTC (an arbitrary offset is not
        // reliably honoured): send the UTC instant of the site day's midnight.
        var day = SiteTime.FromWall(wall.Date, zone).ToUniversalTime();
        var (items, _, _) = await StudioReference.WalkAsync(async offset =>
        {
            var r = await _gw.CallAsync(auth => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = auth.SiteId, Authorization = auth.Token, RequestSessionTypeIds = [body.SessionTypeId],
                RequestStartDate = day, RequestEndDate = day,
                RequestLimit = StudioReference.PageSize, RequestOffset = offset,
            }, null, ct), false, ct);
            return ((IReadOnlyList<Availability>)(r.Availabilities ?? []), r.PaginationResponse?.TotalResults);
        });

        // BookableEndDateTime is the last time a session can START in that availability (site local).
        var covering = items.Where(a => a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null)
            .Where(a => a.StartDateTime!.Value.DateTime <= wall &&
                        wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime)
            .ToList();
        var chosen = covering.FirstOrDefault(a => (body.StaffId is null || a.Staff!.Id == body.StaffId) &&
                                                  (body.LocationId is null || a.Location!.Id == body.LocationId));
        if (chosen is null)
            throw covering.Count > 0
                ? new StudioException(422, "trainer-or-location-not-available", "That trainer or location is not free at that time.")
                : new StudioException(409, "no-trainer-free", "No trainer is free at that time.");

        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;
        var start = SiteTime.FromWall(wall, zone);
        var end = TimeZoneInfo.ConvertTime(start.AddMinutes(minutes), zone);
        return new BookingFacts(start.UtcDateTime, end.UtcDateTime, chosen.Staff!.Id, chosen.Location!.Id);
    }

    // ------------------------------------------------------------------ booking claims

    private sealed record BookingFacts(DateTime StartUtc, DateTime EndUtc, long? StaffId, int? LocationId);

    /// <summary>
    /// Takes the claim for (shopper, kind, target). The primary key refuses a second claim; the second caller waits
    /// (within the budget) for the first to settle and is handed the first one's booking.
    /// </summary>
    private async Task<(StudioBooking Row, bool Owner, bool WasCancelled)> AcquireAsync(string shopperKey, string kind,
        string targetKey, long targetId, Func<Task<BookingFacts>> validate, CancellationToken ct)
    {
        BookingFacts? facts = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.ShopperKey == shopperKey && b.Kind == kind && b.TargetKey == targetKey, ct);

            if (row is null || row.Status == StudioBooking.Cancelled)
            {
                facts ??= await validate();
                if (row is null)
                {
                    row = new StudioBooking
                    {
                        ShopperKey = shopperKey, Kind = kind, TargetKey = targetKey, BookingId = Guid.NewGuid(),
                        Status = StudioBooking.Claimed, MindbodyTargetId = targetId, MindbodyClientId = string.Empty,
                        StartUtc = facts.StartUtc, EndUtc = facts.EndUtc, StaffId = facts.StaffId, LocationId = facts.LocationId,
                        ClaimedUtc = DateTime.UtcNow,
                    };
                    _db.StudioBookings.Add(row);
                    try { await _db.SaveChangesAsync(ct); return (row, true, false); }   // the claim
                    catch (Exception ex) when (IsClaimRefused(ex)) { _db.ChangeTracker.Clear(); continue; }   // lost the race: read the winner's row
                }
                row.Status = StudioBooking.Claimed;
                row.BookingId = Guid.NewGuid();
                row.MindbodyRefId = null;
                row.StartUtc = facts.StartUtc; row.EndUtc = facts.EndUtc; row.StaffId = facts.StaffId; row.LocationId = facts.LocationId;
                row.ClaimedUtc = DateTime.UtcNow;
                row.Version++;
                try { await _db.SaveChangesAsync(ct); return (row, true, true); }
                catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); continue; }
            }

            if (row.Status == StudioBooking.Booked) return (row, false, false);

            // Claimed / Cancelling by someone else, or Unknown: wait for them, or settle it ourselves when stale.
            if (row.Status == StudioBooking.Unknown || DateTime.UtcNow - row.ClaimedUtc > Lease)
            {
                await SettleAsync(row);
                continue;
            }
            await WaitAsync(ct);
        }
    }

    /// <summary>The store refused a second claim for the same key (SQL Server: DbUpdateException; the in-memory store: ArgumentException).</summary>
    private static bool IsClaimRefused(Exception ex) =>
        ex is DbUpdateException || ex is ArgumentException ||
        (ex is InvalidOperationException && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private async Task WaitAsync(CancellationToken ct)
    {
        try { await Task.Delay(Poll, ct); }
        catch (OperationCanceledException) when (!_callerAborted.IsCancellationRequested)
        {
            throw new StudioException(409, "request-in-progress", "The same request is still being processed; try again in a moment.");
        }
    }

    /// <summary>The claim holder, once Mindbody has answered (or has been settled by a re-read).</summary>
    private async Task<StudioBookingDto> OwnerBookAsync(StudioBooking row, bool wasCancelled, TimeZoneInfo zone,
        Func<string, Task<long?>> book, ApplicationUser user, ClientProfileRequest? profile, CancellationToken ct)
    {
        try
        {
            var clientId = await EnsureClientAsync(row.ShopperKey, user, profile, ct);
            row.MindbodyClientId = clientId;
            row.Version++;
            await _db.SaveChangesAsync(ct);

            var refId = await book(clientId);
            await FinishAsync(row, StudioBooking.Booked, refId);
            return ToDto(row, zone);
        }
        catch (UnknownOutcomeException)
        {
            // Settle here: the write may have landed. Re-read the client's schedule with a fresh short budget.
            var found = await ProbeAsync(row);
            if (found.State == true)
            {
                await FinishAsync(row, StudioBooking.Booked, found.RefId);
                return ToDto(row, zone);
            }
            if (found.State == false)
            {
                await ReleaseAsync(row, wasCancelled);
                throw new StudioException(503, "studio-unavailable", "The booking was not made; please try again.");
            }
            row.Status = StudioBooking.Unknown;
            row.Version++;
            await SaveQuietlyAsync();
            throw new StudioException(503, "booking-outcome-unknown", "The studio did not confirm the booking; try again in a moment and it will be settled.");
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, wasCancelled);   // refused: free the claim
            throw;
        }
    }

    private async Task FinishAsync(StudioBooking row, string status, long? refId)
    {
        row.Status = status;
        if (refId.HasValue) row.MindbodyRefId = refId;
        row.ClaimedUtc = DateTime.UtcNow;
        row.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync(StudioBooking row, bool wasCancelled)
    {
        try
        {
            if (wasCancelled) { row.Status = StudioBooking.Cancelled; row.ClaimedUtc = DateTime.UtcNow; row.Version++; }
            else _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not release a booking claim; it will expire."); _db.ChangeTracker.Clear(); }
    }

    private async Task SaveQuietlyAsync()
    {
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not record an unknown outcome."); _db.ChangeTracker.Clear(); }
    }

    /// <summary>A write that cannot tell whether Mindbody acted (connection lost, timeout, unreadable 2xx).</summary>
    private async Task<T> WriteAsync<T>(Func<MindbodyAuth, Task<T>> call, CancellationToken ct)
    {
        try { return await _gw.CallAsync(call, true, ct); }
        catch (OperationCanceledException ex) { throw new UnknownOutcomeException(ex); }
    }

    // ------------------------------------------------------------------ re-reading Mindbody to settle a write

    private readonly record struct ProbeResult(bool? State, long? RefId);

    /// <summary>Is the booking on the client's schedule? State null: could not tell.</summary>
    private async Task<ProbeResult> ProbeAsync(StudioBooking row)
    {
        if (string.IsNullOrEmpty(row.MindbodyClientId)) return new ProbeResult(false, null);   // never reached Mindbody
        using var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var zone = await _ref.GetZoneAsync(fresh.Token);
            var startWall = SiteTime.ToWall(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone);
            var from = new DateTimeOffset(startWall.Date.AddDays(-1), TimeSpan.Zero);
            var to = new DateTimeOffset(startWall.Date.AddDays(2), TimeSpan.Zero);
            var r = await _gw.CallAsync(auth => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = auth.SiteId, Authorization = auth.Token, RequestClientId = row.MindbodyClientId,
                RequestStartDate = from, RequestEndDate = to, RequestLimit = 200,
            }, null, fresh.Token), false, fresh.Token);

            foreach (var v in r.Visits ?? [])
            {
                if (v.LateCancelled == true) continue;
                if (string.Equals(v.AppointmentStatus?.ToString(), "Cancelled", StringComparison.OrdinalIgnoreCase)) continue;
                if (row.Kind == StudioBooking.KindClass && v.ClassId == row.MindbodyTargetId)
                    return new ProbeResult(true, v.Id);
                if (row.Kind == StudioBooking.KindAppointment && v.AppointmentId != null &&
                    (row.MindbodyRefId == v.AppointmentId ||
                     (row.MindbodyRefId is null && v.StartDateTime.HasValue && v.StartDateTime.Value.DateTime == startWall &&
                      (row.StaffId is null || v.StaffId == row.StaffId))))
                    return new ProbeResult(true, v.AppointmentId);
            }
            return new ProbeResult(false, null);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogWarning("Could not re-read the client schedule to settle booking {BookingId}.", row.BookingId);
            return new ProbeResult(null, null);
        }
    }

    /// <summary>Settles a claim whose holder is gone (lease passed) or whose outcome was unknown.</summary>
    private async Task SettleAsync(StudioBooking row)
    {
        var probe = await ProbeAsync(row);
        if (probe.State is null) throw new StudioException(503, "studio-unavailable", "The booking is being settled; try again in a moment.");
        row.Status = probe.State == true ? StudioBooking.Booked : StudioBooking.Cancelled;
        if (probe.RefId.HasValue) row.MindbodyRefId = probe.RefId;
        row.ClaimedUtc = DateTime.UtcNow;
        row.Version++;
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { /* somebody else settled it first */ }
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioBookingDto> CancelAsync(StudioCaller caller, string kind, Guid bookingId, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            var zone = await _ref.GetZoneAsync(ct);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                _db.ChangeTracker.Clear();
                var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingId == bookingId && b.Kind == kind, ct);
                // not found and not yours look the same
                if (row is null || row.ShopperKey != caller.ShopperKey)
                    throw new StudioException(404, "unknown-booking", "There is no such booking.");

                switch (row.Status)
                {
                    case StudioBooking.Cancelled:
                        return ToDto(row, zone);   // a repeated cancel gets the same success
                    case StudioBooking.Booked:
                        row.Status = StudioBooking.Cancelling;                  // the claim on the cancel
                        row.ClaimedUtc = DateTime.UtcNow;
                        row.Version++;
                        try { await _db.SaveChangesAsync(ct); }
                        catch (DbUpdateConcurrencyException) { continue; }
                        return await OwnerCancelAsync(row, zone, ct);
                    default:
                        if (row.Status == StudioBooking.Unknown || DateTime.UtcNow - row.ClaimedUtc > Lease) await SettleAsync(row);
                        else await WaitAsync(ct);
                        continue;
                }
            }
        });

    private async Task<StudioBookingDto> OwnerCancelAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            if (row.Kind == StudioBooking.KindClass)
                await WriteAsync(auth => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = (int)row.MindbodyTargetId, ClientId = row.MindbodyClientId, SendEmail = false,
                    },
                }, MindbodyGateway.NoRetry, ct), ct);
            else
                await WriteAsync(auth => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = auth.SiteId, Authorization = auth.Token,
                    Body = new UpdateAppointmentRequest { AppointmentId = row.MindbodyRefId!.Value, Execute = "cancel" },
                }, MindbodyGateway.NoRetry, ct), ct);
            await FinishAsync(row, StudioBooking.Cancelled, null);
            return ToDto(row, zone);
        }
        catch (UnknownOutcomeException)
        {
            var probe = await ProbeAsync(row);
            if (probe.State == false) { await FinishAsync(row, StudioBooking.Cancelled, null); return ToDto(row, zone); }
            if (probe.State == true) await FinishAsync(row, StudioBooking.Booked, null);
            // State null: left as Cancelling; the next request settles it
            throw new StudioException(503, "studio-unavailable", "The studio did not confirm the cancellation; please try again.");
        }
        catch (StudioException)
        {
            await FinishAsync(row, StudioBooking.Booked, null);   // refused: still booked
            throw;
        }
    }

    // ------------------------------------------------------------------ the shopper as a Mindbody client

    /// <summary>Find-or-create of the shopper's Mindbody client, once per shopper.</summary>
    private async Task<string> EnsureClientAsync(string shopperKey, ApplicationUser user, ClientProfileRequest? profile, CancellationToken ct)
    {
        var validated = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperKey == shopperKey, ct);
            if (link?.Status == StudioClientLink.Linked) return link.MindbodyClientId;

            if (link is null)
            {
                if (!validated) { profile = await ValidateProfileAsync(user, profile, ct); validated = true; }
                var claim = new StudioClientLink
                {
                    ShopperKey = shopperKey, MindbodyClientId = ClientRef(shopperKey), Status = StudioClientLink.Claimed,
                    HomeLocationId = profile!.HomeLocationId!.Value, ClaimedUtc = DateTime.UtcNow,
                };
                _db.StudioClientLinks.Add(claim);
                try { await _db.SaveChangesAsync(ct); }                                 // the claim
                catch (Exception ex) when (IsClaimRefused(ex)) { _db.ChangeTracker.Clear(); continue; }
                return await CreateClientAsync(claim, user, profile, ct);
            }

            // somebody else holds the claim: wait for it, or take it over when the holder is gone
            if (DateTime.UtcNow - link.ClaimedUtc > Lease && profile?.HomeLocationId != null)
            {
                var tracked = await _db.StudioClientLinks.FirstAsync(l => l.ShopperKey == shopperKey, ct);
                tracked.ClaimedUtc = DateTime.UtcNow;
                tracked.Version++;
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { _db.Entry(tracked).State = EntityState.Detached; continue; }
                return await CreateClientAsync(tracked, user, profile, ct);
            }
            await WaitAsync(ct);
        }
    }

    private async Task<string> CreateClientAsync(StudioClientLink claim, ApplicationUser user, ClientProfileRequest profile, CancellationToken ct)
    {
        var clientRef = claim.MindbodyClientId;
        try
        {
            var existing = await FindClientAsync(clientRef, ct);
            if (existing is null)
            {
                // an existing studio client with the same name and email is adopted only when the eShop e-mail is confirmed
                var (first, last) = Names(user, profile);
                var dup = await FindDuplicateAsync(user.Email, first, last, clientRef, ct);
                if (dup is not null)
                {
                    if (!user.EmailConfirmed)
                        throw new StudioException(409, "studio-client-exists", "The studio already has a client with this name and e-mail; ask the front desk to link it.");
                    existing = dup;
                }
            }
            if (existing is null)
            {
                try { existing = await AddClientAsync(clientRef, user, profile, ct); }
                catch (StudioException ex) when (ex.Status is 422 or 409)
                {
                    // the create was refused: the client may exist now (a race with another instance); re-read by reference
                    existing = await FindClientAsync(clientRef, ct);
                    if (existing is null) throw;
                }
            }
            claim.MindbodyClientId = existing;
            claim.Status = StudioClientLink.Linked;
            claim.ClaimedUtc = DateTime.UtcNow;
            claim.Version++;
            await _db.SaveChangesAsync(CancellationToken.None);
            return existing;
        }
        catch (UnknownOutcomeException)
        {
            // the create may have landed: look the client up by the reference we sent
            string? found = null;
            using (var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                try { found = await FindClientAsync(clientRef, fresh.Token); } catch (Exception ex) when (ex is StudioException or OperationCanceledException) { }
            }
            if (found is not null)
            {
                claim.Status = StudioClientLink.Linked; claim.ClaimedUtc = DateTime.UtcNow; claim.Version++;
                await _db.SaveChangesAsync(CancellationToken.None);
                return found;
            }
            await ReleaseClientClaimAsync(claim);
            throw new StudioException(503, "studio-unavailable", "The studio did not answer; please try again.");
        }
        catch (StudioException)
        {
            await ReleaseClientClaimAsync(claim);
            throw;
        }
    }

    private async Task ReleaseClientClaimAsync(StudioClientLink claim)
    {
        try { _db.StudioClientLinks.Remove(claim); await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not release a client claim; it will expire."); _db.ChangeTracker.Clear(); }
    }

    private async Task<string?> FindClientAsync(string clientRef, CancellationToken ct)
    {
        var r = await _gw.CallAsync(auth => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = auth.SiteId, Authorization = auth.Token, RequestClientIDs = [clientRef], RequestIncludeInactive = true,
        }, null, ct), false, ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientRef, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string?> FindDuplicateAsync(string? email, string first, string last, string clientRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var r = await _gw.CallAsync(auth => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = auth.SiteId, Authorization = auth.Token, RequestEmail = email, RequestFirstName = first, RequestLastName = last,
        }, null, ct), false, ct);
        return r.ClientDuplicates?.FirstOrDefault(d => d.Id != null && !string.Equals(d.Id, clientRef, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> AddClientAsync(string clientRef, ApplicationUser user, ClientProfileRequest p, CancellationToken ct)
    {
        var (first, last) = Names(user, p);
        var r = await WriteAsync(auth => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = auth.SiteId, Authorization = auth.Token,
            Body = new AddClientRequest
            {
                FirstName = first, LastName = last, NewId = clientRef, Email = user.Email,
                AddressLine1 = p.AddressLine1, City = p.City, State = p.State, PostalCode = p.PostalCode,
                BirthDate = new DateTimeOffset(p.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                MobilePhone = p.MobilePhone, ReferredBy = p.ReferredBy,
                HomeLocation = new Location { Id = p.HomeLocationId },
                ReactivateInactiveClient = true,
                SendScheduleEmails = false, SendAccountEmails = false, SendPromotionalEmails = false,
            },
        }, MindbodyGateway.NoRetry, ct), ct);
        // PartialSuccess means the client exists: never retry AddClient
        return r.Client?.Id ?? throw new StudioException(502, "studio-unavailable", "Mindbody did not return the new client.");
    }

    private static (string First, string Last) Names(ApplicationUser user, ClientProfileRequest p)
    {
        // the eShop identity carries no personal name: use what the shopper gave, else derive from the e-mail address
        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = local.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        var first = !string.IsNullOrWhiteSpace(p.FirstName) ? p.FirstName!.Trim() : parts.FirstOrDefault() ?? local;
        var last = !string.IsNullOrWhiteSpace(p.LastName) ? p.LastName!.Trim() : parts.Length > 1 ? parts[^1] : "Shopper";
        return (first, last);
    }

    private async Task<ClientProfileRequest> ValidateProfileAsync(ApplicationUser user, ClientProfileRequest? p, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(bool ok, string name) { if (!ok) missing.Add(name); }
        Need(!string.IsNullOrWhiteSpace(p?.AddressLine1), "addressLine1");
        Need(!string.IsNullOrWhiteSpace(p?.City), "city");
        Need(!string.IsNullOrWhiteSpace(p?.State), "state");
        Need(!string.IsNullOrWhiteSpace(p?.PostalCode), "postalCode");
        Need(p?.BirthDate != null, "birthDate");
        Need(!string.IsNullOrWhiteSpace(p?.MobilePhone), "mobilePhone");
        Need(!string.IsNullOrWhiteSpace(p?.ReferredBy), "referredBy");
        Need(p?.HomeLocationId != null, "homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(422, "client-profile-required",
                "A first booking needs the new-client details: " + string.Join(", ", missing) + ".");
        if (p!.BirthDate > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(422, "invalid-birth-date", "birthDate is in the future.");

        var locations = await _ref.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == p.HomeLocationId))
            throw new StudioException(422, "unknown-home-location", "That is not one of the studio's locations.");

        var referrals = await _ref.GetReferralTypesAsync(ct);
        var match = referrals.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new StudioException(422, "unknown-referral-type", "referredBy must be one of: " + string.Join(", ", referrals) + ".");
        p = p with { ReferredBy = match };

        // every field the studio requires of a client must be one this request collected
        var collected = new[] { "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy" };
        var required = await _ref.GetRequiredClientFieldsAsync(ct);
        var notCollected = required.Where(f => !collected.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (notCollected.Count > 0)
            throw new StudioException(422, "studio-requires-more-details",
                "The studio also requires: " + string.Join(", ", notCollected) + ".");
        if (string.IsNullOrWhiteSpace(user.Email) && required.Contains("Email", StringComparer.OrdinalIgnoreCase))
            throw new StudioException(422, "email-required", "The shopper has no e-mail address.");
        return p;
    }

    // ------------------------------------------------------------------ output

    private static StudioBookingDto ToDto(StudioBooking row, TimeZoneInfo zone)
    {
        DateTimeOffset At(DateTime utc) =>
            TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);
        return new StudioBookingDto(row.BookingId, row.Kind, row.Status, row.MindbodyTargetId, At(row.StartUtc), At(row.EndUtc),
            row.LocationId, row.StaffId);
    }
}
