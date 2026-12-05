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
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioService
{
    private const int ClassWindowDays = 7;
    private const int MaxClassRangeDays = 92;
    private const int MaxSlotRangeDays = 1000;
    private const int ClassLookupDays = 92;
    private static readonly TimeSpan PendingStale = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(15);
    private static readonly string[] DeadAppointmentStatuses = { "Cancelled", "LateCancelled", "NoShow" };
    private static readonly HashSet<string> SupportedRequiredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
        "MobilePhone", "ReferredBy", "HomeLocation",
    };

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users)
    {
        _mb = mb;
        _db = db;
        _users = users;
    }

    // ───────────────────────── time helpers ─────────────────────────

    /// <summary>Mindbody sends class/appointment times as the studio's wall-clock time without an offset.</summary>
    private static DateTimeOffset ToInstant(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTimeOffset InSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    private static string Fmt(DateTimeOffset d) => d.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string? text, string name)
    {
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d))
            throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
        return d.Date;
    }

    /// <summary>The store refused a second claim: a key violation (SQL Server) or a duplicate key (EF in-memory).</summary>
    private static bool IsDuplicateClaim(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static string NormalizeKey(string userName) => userName.Trim().ToLowerInvariant();

    // ───────────────────────── feature 1: classes ─────────────────────────

    public async Task<List<StudioClassDto>> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = InSite(_mb.UtcNow, zone).Date;
        var start = string.IsNullOrWhiteSpace(from) ? today : ParseDate(from, "from");
        var end = string.IsNullOrWhiteSpace(to) ? (string.IsNullOrWhiteSpace(from) ? today : start).AddDays(7) : ParseDate(to, "to");
        if (end < start) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if ((end - start).TotalDays > MaxClassRangeDays) throw StudioException.BadRequest($"The range must not exceed {MaxClassRangeDays} days.");

        var found = new Dictionary<int, Class>();
        for (var windowStart = start; windowStart <= end; windowStart = windowStart.AddDays(ClassWindowDays))
        {
            var windowEnd = windowStart.AddDays(ClassWindowDays - 1);
            if (windowEnd > end) windowEnd = end;
            foreach (var c in await _mb.GetClassesAsync(windowStart, windowEnd, null, ct))
                if (c.Id is int id) found[id] = c;
        }

        var now = _mb.UtcNow;
        return found.Values
            .Select(c => (Class: c, Start: ClassStart(c, zone)))
            .Where(x => x.Start is not null && x.Start.Value.Date >= start && x.Start.Value.Date <= end)
            .Where(x => IsOfferedToShoppers(x.Class, zone, now))
            .OrderBy(x => ToInstant(x.Start!.Value, zone))
            .Select(x => ToDto(x.Class, zone))
            .ToList();
    }

    private static DateTime? ClassStart(Class c, TimeZoneInfo zone) => c.StartDateTime?.DateTime;

    private static bool IsOfferedToShoppers(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (ToInstant(c.StartDateTime.Value.DateTime, zone) <= now) return false;
        var w = c.BookingWindow;
        if (w?.StartDateTime is { } ws && ToInstant(ws.DateTime, zone) > now) return false;
        if (w?.EndDateTime is { } we && ToInstant(we.DateTime, zone) < now) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = Fmt(ToInstant(c.StartDateTime!.Value.DateTime, zone)),
        EndTime = Fmt(ToInstant(c.EndDateTime!.Value.DateTime, zone)),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Instructor = c.Staff?.DisplayName ?? c.Staff?.Name,
        MaxCapacity = c.MaxCapacity,
        TotalBooked = c.TotalBooked,
        IsWaitlistAvailable = c.IsWaitlistAvailable,
    };

    // ───────────────────────── feature 2: session times ─────────────────────────

    public async Task<List<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        var start = ParseDate(from, "from");
        var end = ParseDate(to, "to");
        if (end < start) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if ((end - start).TotalDays > MaxSlotRangeDays) throw StudioException.BadRequest($"The range must not exceed {MaxSlotRangeDays} days.");

        var sessionType = await FindAppointmentSessionTypeAsync(sessionTypeId, ct);
        var length = sessionType.DefaultTimeLength
                     ?? throw new StudioException(422, "This session type has no default length, so its times cannot be listed.");

        var zone = await _mb.GetSiteZoneAsync(ct);
        var times = (await _mb.GetActiveSessionTimesAsync(sessionTypeId, ct)).Select(ParseTimeOfDay).Distinct().OrderBy(t => t).ToList();
        var now = _mb.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var wall = day + tod;
                if (zone.IsInvalidTime(wall)) continue;
                var s = ToInstant(wall, zone);
                if (s <= now) continue;
                slots.Add(new StudioSlotDto
                {
                    StartTime = Fmt(InSite(s, zone)),
                    EndTime = Fmt(InSite(s.AddMinutes(length), zone)),
                });
            }
        }
        return slots;
    }

    private static TimeSpan ParseTimeOfDay(string text)
    {
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1)) return ts;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d.TimeOfDay;
        throw new StudioException(502, "The studio service returned a session time that could not be read.");
    }

    private async Task<SessionType> FindAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var all = await _mb.GetSessionTypesAsync(ct);
        var st = all.FirstOrDefault(s => s.Id == sessionTypeId && string.Equals(s.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase));
        return st ?? throw StudioException.NotFound($"Session type {sessionTypeId} is not a one-to-one session type the studio offers.");
    }

    // ───────────────────────── studio client (find or create, once) ─────────────────────────

    private async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var key = NormalizeKey(userName);
        for (var round = 0; round < 6; round++)
        {
            var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == key, ct);
            if (link is { State: StudioClientLink.Linked, MindbodyClientId: not null })
                return link.MindbodyClientId;

            var owned = false;
            if (link is null)
            {
                var checkedDetails = await ValidateDetailsAsync(details, ct); // before claiming
                link = new StudioClientLink { UserName = key, State = StudioClientLink.Pending, ClaimedUtc = _mb.UtcNow.UtcDateTime };
                _db.StudioClientLinks.Add(link);
                try { await _db.SaveChangesAsync(ct); owned = true; }
                catch (Exception ex) when (IsDuplicateClaim(ex)) { _db.ChangeTracker.Clear(); continue; } // someone else claimed first
                return await CreateClientAsync(link, userName, checkedDetails, ct);
            }

            // A claim exists and is not finished.
            if (_mb.UtcNow.UtcDateTime - link.ClaimedUtc > PendingStale)
            {
                var checkedDetails = await ValidateDetailsAsync(details, ct);
                link.Version++;
                link.ClaimedUtc = _mb.UtcNow.UtcDateTime;
                try { await _db.SaveChangesAsync(ct); owned = true; }
                catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); continue; }
                if (owned) return await CreateClientAsync(link, userName, checkedDetails, ct);
            }

            _db.ChangeTracker.Clear();
            await Task.Delay(500, ct);
        }
        throw new StudioException(503, "Your studio account is being set up; please try again in a moment.");
    }

    private async Task<string> CreateClientAsync(StudioClientLink link, string userName, StudioClientDetails d, CancellationToken ct)
    {
        string? clientId = null;
        try
        {
            clientId = await _mb.FindClientIdByEmailAsync(userName, ct);
            if (clientId is null)
            {
                var (first, last) = NamesFor(userName, d);
                clientId = await _mb.FindDuplicateClientIdAsync(first, last, userName, ct);
                if (clientId is null)
                {
                    try
                    {
                        var added = await _mb.AddClientAsync(BuildAddClient(userName, first, last, d), ct);
                        clientId = added.Client?.Id;
                        if (string.IsNullOrEmpty(clientId))
                            throw new StudioException(502, "The studio service did not return the new client.");
                    }
                    catch (StudioOutcomeUnknownException)
                    {
                        // The create may have landed: look it up by the e-mail we sent before deciding.
                        clientId = await _mb.FindClientIdByEmailAsync(userName, ct);
                        if (clientId is null) throw;
                    }
                }
            }
        }
        catch
        {
            // Release the claim so the next attempt can try again.
            _db.ChangeTracker.Clear();
            await _db.StudioClientLinks.Where(l => l.UserName == link.UserName && l.State == StudioClientLink.Pending).ExecuteDeleteSafeAsync(_db, ct);
            throw;
        }

        var row = await _db.StudioClientLinks.FirstAsync(l => l.UserName == link.UserName, ct);
        row.State = StudioClientLink.Linked;
        row.MindbodyClientId = clientId;
        row.Version++;
        await _db.SaveChangesAsync(ct);
        return clientId;
    }

    private static (string First, string Last) NamesFor(string userName, StudioClientDetails d)
    {
        if (!string.IsNullOrWhiteSpace(d.FirstName) && !string.IsNullOrWhiteSpace(d.LastName))
            return (d.FirstName.Trim(), d.LastName.Trim());
        // The identity holds no name: derive one from the user name (e-mail local part).
        var local = userName.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(d.FirstName) ? d.FirstName.Trim() : parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = !string.IsNullOrWhiteSpace(d.LastName) ? d.LastName.Trim() : parts.Length > 1 ? Cap(parts[^1]) : "Shopper";
        return (first, last);
    }

    private static AddClientRequest BuildAddClient(string userName, string first, string last, StudioClientDetails d) => new()
    {
        FirstName = first,
        LastName = last,
        Email = userName,
        AddressLine1 = d.AddressLine1!.Trim(),
        City = d.City!.Trim(),
        State = d.State!.Trim(),
        PostalCode = d.PostalCode!.Trim(),
        BirthDate = new DateTimeOffset(DateTime.ParseExact(d.BirthDate!, "yyyy-MM-dd", CultureInfo.InvariantCulture), TimeSpan.Zero),
        MobilePhone = d.MobilePhone!.Trim(),
        ReferredBy = d.ReferralSource,
        HomeLocation = new Location { Id = d.HomeLocationId },
    };

    private async Task<StudioClientDetails> ValidateDetailsAsync(StudioClientDetails? d, CancellationToken ct)
    {
        if (d is null)
            throw StudioException.BadRequest("Your first booking needs your details: homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referralSource.");

        var missing = new List<string>();
        void Need(string name, bool ok) { if (!ok) missing.Add(name); }
        Need("homeLocationId", d.HomeLocationId is > 0);
        Need("addressLine1", !string.IsNullOrWhiteSpace(d.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d.City));
        Need("state", !string.IsNullOrWhiteSpace(d.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d.PostalCode));
        Need("birthDate", !string.IsNullOrWhiteSpace(d.BirthDate));
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d.MobilePhone));
        Need("referralSource", !string.IsNullOrWhiteSpace(d.ReferralSource));
        if (missing.Count > 0)
            throw StudioException.BadRequest("Missing details for your first booking: " + string.Join(", ", missing) + ".");

        if (!DateTime.TryParseExact(d.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth > _mb.UtcNow.UtcDateTime.Date || birth.Year < 1900)
            throw StudioException.BadRequest("birthDate must be a past date written yyyy-MM-dd.");

        var required = await _mb.GetRequiredClientFieldsAsync(ct);
        var unsupported = required.Where(f => !SupportedRequiredFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.BadRequest("The studio also requires: " + string.Join(", ", unsupported) + ", which cannot be collected here.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        var canonical = referrals.FirstOrDefault(r => string.Equals(r, d.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
            throw StudioException.BadRequest("referralSource must be one of: " + string.Join(", ", referrals) + ".");
        d.ReferralSource = canonical;
        return d;
    }

    // ───────────────────────── feature 3 / 6: book a class ─────────────────────────

    public async Task<(StudioBookingResult Result, bool Created)> BookClassAsync(string userName, int classId, StudioClientDetails? details, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var cls = await FindClassAsync(classId, zone, ct);
        EnsureBookableByShopper(cls, zone);
        var clientId = await EnsureClientAsync(userName, details, ct);
        return await BookClassForClientAsync(userName, clientId, cls, zone, ct);
    }

    public async Task<(StudioBookingResult Result, bool Created)> BookClassForShopperAsync(string shopper, int classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("'shopper' is required.");
        var user = await _users.FindByNameAsync(shopper.Trim());
        if (user?.UserName is null) throw StudioException.NotFound($"Shopper '{shopper}' does not exist.");

        var zone = await _mb.GetSiteZoneAsync(ct);
        var cls = await FindClassAsync(classId, zone, ct);
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");

        var key = NormalizeKey(user.UserName);
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == key, ct);
        if (link is not { State: StudioClientLink.Linked, MindbodyClientId: not null })
            throw StudioException.Conflict("That shopper has no studio client yet; they must make their first booking themselves.");

        return await BookClassForClientAsync(user.UserName, link.MindbodyClientId, cls, zone, ct);
    }

    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = InSite(_mb.UtcNow, zone).Date;
        var list = await _mb.GetClassesAsync(today.AddDays(-1), today.AddDays(ClassLookupDays), new[] { classId }, ct);
        return list.FirstOrDefault(c => c.Id == classId)
               ?? throw StudioException.NotFound($"Class {classId} was not found in the timetable.");
    }

    private void EnsureBookableByShopper(Class cls, TimeZoneInfo zone)
    {
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (!IsOfferedToShoppers(cls, zone, _mb.UtcNow))
            throw StudioException.Conflict("That class cannot be booked online.");
    }

    private async Task<(StudioBookingResult, bool)> BookClassForClientAsync(string userName, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = ToInstant(cls.StartDateTime!.Value.DateTime, zone);
        var end = ToInstant(cls.EndDateTime!.Value.DateTime, zone);

        async Task<long?> Reconcile(CancellationToken c)
        {
            var day = cls.StartDateTime!.Value.DateTime.Date;
            var visits = await _mb.GetClientScheduleAsync(clientId, day.AddDays(-1), day.AddDays(1), c);
            return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
        }

        async Task<long> DoBook(CancellationToken c)
        {
            var r = await _mb.AddClientToClassAsync(clientId, classId, c);
            if (r.Visit?.Id is long id && r.Visit.WaitlistEntryId is null) return id;
            throw new StudioException(422, "The class could not be booked (it may be full).");
        }

        var (id, created) = await BookAsync(userName, StudioBooking.KindClass, classId.ToString(CultureInfo.InvariantCulture), start.UtcDateTime, clientId, DoBook, Reconcile, ct);
        return (new StudioBookingResult
        {
            BookingId = id.ToString(CultureInfo.InvariantCulture),
            Kind = "class",
            Status = "Booked",
            StartTime = Fmt(start),
            EndTime = Fmt(end),
        }, created);
    }

    // ───────────────────────── feature 3: book a one-to-one session ─────────────────────────

    public async Task<(StudioBookingResult Result, bool Created)> BookAppointmentAsync(
        string userName, int sessionTypeId, long staffId, int locationId, string? startTime, StudioClientDetails? details, CancellationToken ct)
    {
        if (!DateTimeOffset.TryParse(startTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var requested)
            || startTime is null || !(startTime.EndsWith('Z') || startTime.Length > 19 && (startTime[^6] == '+' || startTime[^6] == '-')))
            throw StudioException.BadRequest("'startTime' must be an ISO-8601 date-time with a UTC offset, e.g. 2026-12-07T09:00:00-08:00.");

        var zone = await _mb.GetSiteZoneAsync(ct);
        var sessionType = await FindAppointmentSessionTypeAsync(sessionTypeId, ct);
        if (sessionType.ResourceRequired == true)
            throw new StudioException(422, "This session type needs a resource and cannot be booked online.");

        var start = InSite(requested, zone);
        if (start <= _mb.UtcNow) throw StudioException.Conflict("That time has already passed.");

        // The time must be one the studio offers for this trainer, session type and location.
        var offered = await _mb.GetBookableItemsAsync(sessionTypeId, staffId, locationId, start.Date, ct);
        var ok = offered.Any(a => a.Staff?.Id == staffId && a.Location?.Id == locationId
            && a.StartDateTime is { } s && a.BookableEndDateTime is { } e
            && ToInstant(s.DateTime, zone) <= start && start <= ToInstant(e.DateTime, zone)
            && (start - ToInstant(s.DateTime, zone)).TotalMinutes % 5 == 0);
        if (!ok) throw StudioException.Conflict("That trainer is not bookable at that time.");

        var clientId = await EnsureClientAsync(userName, details, ct);
        var length = sessionType.DefaultTimeLength ?? 0;
        var targetKey = $"{sessionTypeId}:{staffId}:{locationId}:{start.UtcDateTime:yyyyMMddHHmm}";

        async Task<long?> Reconcile(CancellationToken c)
        {
            var list = await _mb.GetClientAppointmentsAsync(clientId, start.Date.AddDays(-1), start.Date.AddDays(1), c);
            return list.FirstOrDefault(a => a.StaffId == staffId && a.SessionTypeId == sessionTypeId
                && a.StartDateTime is { } s && ToInstant(s.DateTime, zone) == start
                && !DeadAppointmentStatuses.Contains(a.Status?.ToString() ?? string.Empty))?.Id;
        }

        async Task<long> DoBook(CancellationToken c)
        {
            var r = await _mb.AddAppointmentAsync(clientId, locationId, sessionTypeId, staffId, start.DateTime, c);
            var id = r.Appointment?.Id;
            return id ?? throw new StudioException(422, "The session could not be booked.");
        }

        var (bookingId, created) = await BookAsync(userName, StudioBooking.KindAppointment, targetKey, start.UtcDateTime, clientId, DoBook, Reconcile, ct);
        return (new StudioBookingResult
        {
            BookingId = bookingId.ToString(CultureInfo.InvariantCulture),
            Kind = "appointment",
            Status = "Booked",
            StartTime = Fmt(start),
            EndTime = Fmt(start.AddMinutes(length)),
        }, created);
    }

    // ───────────────────────── booking claim → SDK call → record ─────────────────────────

    private async Task<(long Id, bool Created)> BookAsync(string userName, string kind, string targetKey, DateTime startUtc, string clientId,
        Func<CancellationToken, Task<long>> doBook, Func<CancellationToken, Task<long?>> reconcile, CancellationToken ct)
    {
        var key = NormalizeKey(userName);
        for (var round = 0; round < 8; round++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == key && b.Kind == kind && b.TargetKey == targetKey, ct);
            var takeOver = false;

            if (row is null)
            {
                row = new StudioBooking
                {
                    UserName = key, Kind = kind, TargetKey = targetKey, State = StudioBooking.Pending,
                    MindbodyClientId = clientId, StartUtc = startUtc, ClaimedUtc = _mb.UtcNow.UtcDateTime,
                };
                _db.StudioBookings.Add(row);
                try { await _db.SaveChangesAsync(ct); }
                catch (Exception ex) when (IsDuplicateClaim(ex)) { _db.ChangeTracker.Clear(); continue; } // the store refused the second claim
                return (await PerformBookAsync(row, doBook, reconcile, ct), true);
            }

            switch (row.State)
            {
                case StudioBooking.Booked when row.MindbodyBookingId is long existing:
                    return (existing, false);

                case StudioBooking.Cancelling:
                    throw StudioException.Conflict("That booking is being cancelled; try again in a moment.");

                case StudioBooking.Cancelled:
                    takeOver = true;
                    break;

                case StudioBooking.Pending when _mb.UtcNow.UtcDateTime - row.ClaimedUtc > PendingStale:
                {
                    // A claim nobody finished: settle it by re-reading Mindbody before doing anything else.
                    var found = await reconcile(ct);
                    if (found is long f)
                    {
                        row.State = StudioBooking.Booked; row.MindbodyBookingId = f; row.Version++;
                        try { await _db.SaveChangesAsync(ct); return (f, false); }
                        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); continue; }
                    }
                    takeOver = true;
                    break;
                }

                default: // Pending and fresh: another request is booking it right now
                    _db.ChangeTracker.Clear();
                    await Task.Delay(500, ct);
                    if (round >= PendingWait.TotalMilliseconds / 500 - 1) throw new StudioException(503, "That booking is in progress; please try again.");
                    continue;
            }

            if (takeOver)
            {
                row.State = StudioBooking.Pending; row.MindbodyBookingId = null; row.MindbodyClientId = clientId;
                row.StartUtc = startUtc; row.ClaimedUtc = _mb.UtcNow.UtcDateTime; row.Version++;
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); continue; }
                return (await PerformBookAsync(row, doBook, reconcile, ct), true);
            }
        }
        throw new StudioException(503, "That booking is in progress; please try again.");
    }

    private async Task<long> PerformBookAsync(StudioBooking row, Func<CancellationToken, Task<long>> doBook, Func<CancellationToken, Task<long?>> reconcile, CancellationToken ct)
    {
        long id;
        try
        {
            // The client may already be enrolled (booked at the front desk, or our own record was lost): look first.
            if (await reconcile(ct) is long already)
            {
                await SetStateAsync(row, StudioBooking.Booked, already);
                return already;
            }
            id = await doBook(ct);
        }
        catch (StudioOutcomeUnknownException unknown)
        {
            // The booking may have landed: settle it here, before answering.
            long? found;
            try { found = await reconcile(ct); }
            catch (StudioException) { throw unknown; } // still unknown: the claim stays Pending and is settled by the next attempt
            if (found is not long f)
            {
                await SetStateAsync(row, StudioBooking.Cancelled, null);
                throw new StudioException(503, "The studio service did not confirm the booking; nothing was booked, please try again.", null, unknown);
            }
            id = f;
        }
        catch (StudioException refused) when (refused is not StudioOutcomeUnknownException)
        {
            // Mindbody may refuse because the client is already enrolled (e.g. booked at the front desk).
            long? found = null;
            try { found = await reconcile(ct); } catch (StudioException) { }
            if (found is not long f)
            {
                await SetStateAsync(row, StudioBooking.Cancelled, null);
                throw;
            }
            id = f;
        }

        await SetStateAsync(row, StudioBooking.Booked, id);
        return id;
    }

    private async Task SetStateAsync(StudioBooking row, string state, long? bookingId)
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                row.State = state;
                if (bookingId is not null || state == StudioBooking.Cancelled && row.MindbodyBookingId is null) row.MindbodyBookingId = bookingId ?? row.MindbodyBookingId;
                row.Version++;
                await _db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                await _db.Entry(row).ReloadAsync(CancellationToken.None);
            }
        }
    }

    // ───────────────────────── feature 4: cancel ─────────────────────────

    public async Task<StudioBookingResult> CancelAsync(string userName, string kind, string bookingIdText, CancellationToken ct)
    {
        if (!long.TryParse(bookingIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var bookingId))
            throw StudioException.NotFound("Booking not found.");

        var key = NormalizeKey(userName);
        for (var round = 0; round < 8; round++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == key && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);
            if (row is null) throw StudioException.NotFound("Booking not found.");
            var result = new StudioBookingResult { BookingId = bookingIdText, Kind = kind == StudioBooking.KindClass ? "class" : "appointment", Status = "Cancelled" };

            switch (row.State)
            {
                case StudioBooking.Cancelled:
                    return result; // cancelling twice is a success

                case StudioBooking.Cancelling:
                    _db.ChangeTracker.Clear();
                    await Task.Delay(500, ct);
                    continue;

                case StudioBooking.Booked:
                    if (row.StartUtc <= _mb.UtcNow.UtcDateTime)
                        throw StudioException.Conflict("That booking has already started and cannot be cancelled online.");
                    row.State = StudioBooking.Cancelling; row.ClaimedUtc = _mb.UtcNow.UtcDateTime; row.Version++;
                    try { await _db.SaveChangesAsync(ct); }
                    catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); continue; }
                    await PerformCancelAsync(row, bookingId, ct);
                    return result;

                default:
                    throw StudioException.NotFound("Booking not found.");
            }
        }
        throw new StudioException(503, "That booking is being cancelled; please try again.");
    }

    private async Task PerformCancelAsync(StudioBooking row, long bookingId, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var day = InSite(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone).Date;

        async Task<bool> IsGone(CancellationToken c)
        {
            if (row.Kind == StudioBooking.KindClass)
            {
                var classId = int.Parse(row.TargetKey, CultureInfo.InvariantCulture);
                var visits = await _mb.GetClientScheduleAsync(row.MindbodyClientId, day.AddDays(-1), day.AddDays(1), c);
                return !visits.Any(v => v.ClassId == classId && v.LateCancelled != true);
            }
            var list = await _mb.GetClientAppointmentsAsync(row.MindbodyClientId, day.AddDays(-1), day.AddDays(1), c);
            var a = list.FirstOrDefault(x => x.Id == bookingId);
            return a is null || DeadAppointmentStatuses.Contains(a.Status?.ToString() ?? string.Empty);
        }

        try
        {
            if (row.Kind == StudioBooking.KindClass)
                await _mb.RemoveClientFromClassAsync(row.MindbodyClientId, int.Parse(row.TargetKey, CultureInfo.InvariantCulture),
                    bookingId <= int.MaxValue ? (int)bookingId : null, ct);
            else
                await _mb.CancelAppointmentAsync(bookingId, ct);
        }
        catch (StudioException ex)
        {
            // Refused or unknown: re-read Mindbody. If the booking is gone it is cancelled, whatever the answer was.
            var gone = false;
            try { gone = await IsGone(ct); } catch (StudioException) { }
            if (!gone)
            {
                await SetStateAsync(row, StudioBooking.Booked, null); // put it back; nothing was cancelled
                if (ex is StudioOutcomeUnknownException)
                    throw new StudioException(503, "The studio service did not confirm the cancellation; please try again.", null, ex);
                throw;
            }
        }
        await SetStateAsync(row, StudioBooking.Cancelled, null);
    }

    // ───────────────────────── feature 5: trainers ─────────────────────────

    public async Task<StudioTrainersResult> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var staff = await _mb.GetAllStaffAsync(includeInactive, ct);
        var dtos = staff.Select(s => new StudioTrainerDto
        {
            Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, Name = s.Name, DisplayName = s.DisplayName,
            Bio = s.Bio, ImageUrl = s.ImageUrl, Email = s.Email, MobilePhone = s.MobilePhone, HomePhone = s.HomePhone,
            WorkPhone = s.WorkPhone, Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode,
            Country = s.Country, Active = s.Active, ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor,
        }).ToList();
        return new StudioTrainersResult
        {
            TotalTrainers = dtos.Count,
            Trainers = dtos,
            ContactDetailsComplete = dtos.Count == 0 || dtos.Any(t => t.Email is not null || t.MobilePhone is not null || t.HomePhone is not null || t.WorkPhone is not null || t.Address is not null),
        };
    }
}

internal static class StudioQueryExtensions
{
    public static async Task ExecuteDeleteSafeAsync<T>(this IQueryable<T> query, DbContext db, CancellationToken ct) where T : class
    {
        // ExecuteDelete is not supported by the in-memory provider, so remove tracked rows.
        db.RemoveRange(await query.ToListAsync(CancellationToken.None));
        try { await db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); }
    }
}
