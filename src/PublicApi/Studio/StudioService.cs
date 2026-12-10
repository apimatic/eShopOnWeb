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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio features. Every public method runs inside one time budget; every write to Mindbody follows
/// claim (a row in the app's own store) -> SDK call -> record the result, and a failure after which Mindbody may have
/// acted is settled by re-reading Mindbody before the method answers.
/// </summary>
public class StudioService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private const int MAX_RANGE_DAYS = 31;
    private const string ISO = "yyyy-MM-dd'T'HH:mm:sszzz";

    private readonly MindbodyGateway _mb;
    private readonly StudioCatalog _catalog;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioCatalog catalog, AppIdentityDbContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _catalog = catalog;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "timeout", "The request took too long; it is safe to send it again.");
        }
    }

    private static string Iso(DateTimeOffset t) => t.ToString(ISO, CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassList> ListClassesAsync(string? from, string? to, CancellationToken ct) => Bounded(async token =>
    {
        var clock = await _catalog.GetClockAsync(token);
        var today = clock.Today(DateTimeOffset.UtcNow);
        var fromDate = ParseDate(from, "from") ?? today;
        var toDate = ParseDate(to, "to") ?? (from is null ? today.AddDays(7) : fromDate.AddDays(7));
        ValidateRange(fromDate, toDate);

        var (classes, complete) = await ReadClassesAsync(clock, fromDate, toDate, null, token);
        var now = DateTimeOffset.UtcNow;
        var list = classes
            .Where(c => IsAttendable(c, now))
            .Where(c => { var d = DateOnly.FromDateTime(clock.ToLocal(c.StartDateTime!.Value).DateTime); return d >= fromDate && d <= toDate; })
            .OrderBy(c => c.StartDateTime)
            .Select(c => ToDto(c, clock))
            .ToList();
        return new StudioClassList(list, complete);
    }, ct);

    private async Task<(List<Class> Items, bool Complete)> ReadClassesAsync(SiteClock clock, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        // only the date of each bound is compared; noon keeps the date stable whatever zone Mindbody reads it in
        var start = clock.At(from, new TimeOnly(12, 0));
        var end = clock.At(to, new TimeOnly(12, 0));
        var (read, complete) = await _mb.ReadAllAsync<Class>(async (t, limit, offset) =>
        {
            var r = await _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClassIds = ids,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct);
            return (r.Classes, r.PaginationResponse);
        }, ct);
        return (read.Select(c => NormalizeTimes(c, clock)).ToList(), complete);
    }

    private static Class NormalizeTimes(Class c, SiteClock clock) => c with
    {
        StartDateTime = c.StartDateTime is { } s ? clock.FromWall(s) : null,
        EndDateTime = c.EndDateTime is { } e ? clock.FromWall(e) : null,
        BookingWindow = c.BookingWindow is { } w
            ? w with { StartDateTime = w.StartDateTime is { } ws ? clock.FromWall(ws) : null, EndDateTime = w.EndDateTime is { } we ? clock.FromWall(we) : null }
            : null
    };

    /// <summary>A class a shopper can attend: on the timetable for clients, not cancelled, not started, inside its booking window, with room.</summary>
    private static bool IsAttendable(Class c, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true) return false;
        if (c.Active != true) return false;
        if (c.IsAvailable == false) return false;
        if (c.StartDateTime <= now) return false;
        var w = c.BookingWindow;
        if (w?.StartDateTime is { } ws && now < ws) return false;
        if (w?.EndDateTime is { } we && now > we) return false;
        return HasRoom(c);
    }

    private static bool HasRoom(Class c)
    {
        if (c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max) return false;
        if (c.WebCapacity is > 0 && c.WebBooked is { } wb && wb >= c.WebCapacity) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, SiteClock clock)
    {
        int? left = c.MaxCapacity is { } max && c.TotalBooked is { } b ? Math.Max(0, max - b) : null;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name,
            Iso(clock.ToLocal(c.StartDateTime!.Value)), Iso(clock.ToLocal(c.EndDateTime!.Value)),
            c.Staff?.DisplayName ?? c.Staff?.Name, c.Location?.Name, left);
    }

    private static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        // a date-time is accepted too: its own calendar date is what is meant
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, "invalid_date", $"'{name}' must be a date like 2026-12-31.");
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (from > to) throw new StudioException(400, "invalid_range", "'from' must not be after 'to'.");
        if (to.DayNumber - from.DayNumber + 1 > MAX_RANGE_DAYS)
            throw new StudioException(400, "range_too_long", $"At most {MAX_RANGE_DAYS} days can be asked for at once.");
    }

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotList> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct) => Bounded(async token =>
    {
        if (sessionTypeId is null) throw new StudioException(400, "session_type_required", "'sessionTypeId' is required.");
        var fromDate = ParseDate(from, "from") ?? throw new StudioException(400, "from_required", "'from' is required.");
        var toDate = ParseDate(to, "to") ?? throw new StudioException(400, "to_required", "'to' is required.");
        ValidateRange(fromDate, toDate);

        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, token);
        var length = SessionLength(type);
        var clock = await _catalog.GetClockAsync(token);
        var grid = await _catalog.GetSessionGridAsync(sessionTypeId.Value, token);

        var now = DateTimeOffset.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var d = fromDate; d <= toDate; d = d.AddDays(1))
        {
            foreach (var time in grid)
            {
                var start = clock.At(d, time);
                if (start <= now) continue;
                slots.Add(new StudioSlotDto(sessionTypeId.Value, Iso(start), Iso(start.AddMinutes(length))));
            }
        }
        return new StudioSlotList(slots);
    }, ct);

    private async Task<SessionType> RequireAppointmentTypeAsync(int id, CancellationToken ct)
    {
        var types = await _catalog.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == id);
        if (type is null || !string.Equals(type.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase))
            throw new StudioException(404, "session_type_not_found", $"There is no one-to-one session type {id}.");
        return type;
    }

    private static int SessionLength(SessionType type) =>
        type.DefaultTimeLength is > 0
            ? type.DefaultTimeLength.Value
            : throw new MindbodyCallException(502, "mindbody_unreadable", "The studio did not say how long this session lasts.", false, null);

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioTrainerList> ListTrainersAsync(CancellationToken ct) => Bounded(async token =>
    {
        var (staff, complete) = await _mb.ReadAllAsync<Staff>(async (t, limit, offset) =>
        {
            var r = await _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: token);
            return (r.StaffMembers, r.PaginationResponse);
        }, token);

        // without a staff token that may view staff, Mindbody silently answers with a handful of public fields
        if (staff.Count > 0 && staff.All(s => s.Active is null))
            throw new MindbodyCallException(502, "mindbody_masked", "The studio's staff login is not allowed to view staff contact details.", false, null);

        var trainers = staff
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active, s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
        return new StudioTrainerList(trainers, complete);
    }, ct);

    // ------------------------------------------------------------------ studio client (3a)

    private async Task<ApplicationUser> RequireUserAsync(string? userName, bool shopperNamed)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        if (user is null)
            throw shopperNamed
                ? new StudioException(404, "shopper_not_found", "There is no such shopper.")
                : new StudioException(401, "unknown_user", "The signed-in user is unknown.");
        return user;
    }

    private static string MakeNewId(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-studio-client:" + userId));
        return "es" + Convert.ToHexString(hash)[..18].ToLowerInvariant();
    }

    /// <summary>Returns the Mindbody client id for the user, creating the studio client once, from their eShop identity.</summary>
    private async Task<string> EnsureClientAsync(ApplicationUser user, StudioRegistration reg, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, CancellationToken.None);
        if (link is { State: StudioClientLink.LINKED, MindbodyClientId: not null })
            return link.MindbodyClientId;

        var lostClaim = false;
        var clock = await _catalog.GetClockAsync(ct);
        if (link is null)
        {
            var body = await BuildClientAsync(user, reg, clock, MakeNewId(user.Id), ct);
            _db.StudioClientLinks.Add(new StudioClientLink { UserId = user.Id, NewId = MakeNewId(user.Id), State = StudioClientLink.PENDING });
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (IsClaimConflict(ex))
            {
                // a concurrent request claimed it first
                _db.ChangeTracker.Clear();
                link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, CancellationToken.None);
                if (link is null) throw;
                lostClaim = true;
                if (link is { State: StudioClientLink.LINKED, MindbodyClientId: not null }) return link.MindbodyClientId;
            }
            if (!lostClaim)
                return await CreateClientAsync(user.Id, MakeNewId(user.Id), body, ct);
        }

        // a claim exists but is not linked: an earlier attempt did not finish. Look for the client before creating anything.
        var found = await FindClientAsync(link!.NewId, user.Email, reg.FirstName, reg.LastName, ct);
        if (found is not null) return await LinkAsync(user.Id, found);
        if (lostClaim)
        {
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(250, ct);
                var current = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, CancellationToken.None);
                if (current is { State: StudioClientLink.LINKED, MindbodyClientId: not null }) return current.MindbodyClientId;
                if (current is null) break;
            }
            throw new StudioException(409, "registration_in_progress", "Your registration with the studio is being processed; try again in a moment.");
        }

        var again = await BuildClientAsync(user, reg, clock, link.NewId, ct);
        return await CreateClientAsync(user.Id, link.NewId, again, ct);
    }

    /// <summary>The store refused a second claim on the same key (the relational providers raise DbUpdateException; the in-memory one a plain ArgumentException).</summary>
    private static bool IsClaimConflict(Exception ex) =>
        ex is DbUpdateException || (ex is ArgumentException && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private async Task<string> LinkAsync(string userId, string clientId)
    {
        var row = await _db.StudioClientLinks.FirstAsync(l => l.UserId == userId, CancellationToken.None);
        row.MindbodyClientId = clientId;
        row.State = StudioClientLink.LINKED;
        await _db.SaveChangesAsync(CancellationToken.None);
        return clientId;
    }

    private async Task<string> CreateClientAsync(string userId, string newId, AddClientRequest body, CancellationToken ct)
    {
        try
        {
            var response = await _mb.WriteAsync(t => _mb.Client.ClientApi.AddClient(
                new AddClientOperationRequest { SiteId = _mb.SiteId, Authorization = t, Body = body }, cancellationToken: ct), ct);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                var detail = string.Join("; ", (response.Errors ?? new List<OperationErrorResponse>()).Select(e => e.Message).Where(m => m is not null));
                throw new MindbodyCallException(422, "mindbody_rejected", string.IsNullOrEmpty(detail) ? "The studio could not register you." : detail, false, null);
            }
            if (!string.Equals(response.Status?.ToString(), "Success", StringComparison.OrdinalIgnoreCase))
                _logger.LogWarning("Mindbody created client {ClientId} with status {Status}", id, response.Status?.ToString());
            return await LinkAsync(userId, id);
        }
        catch (MindbodyCallException ex)
        {
            // settle the outcome by looking for the client under the key we sent
            try
            {
                var found = await FindClientAsync(newId, body.Email, body.FirstName, body.LastName, ct);
                if (found is not null) return await LinkAsync(userId, found);
            }
            catch (StudioException)
            {
                _logger.LogWarning("Could not confirm whether studio client {NewId} was created; the claim stays pending", newId);
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            if (!ex.Unknown) await ReleaseClientClaimAsync(userId);
            throw;
        }
    }

    private async Task ReleaseClientClaimAsync(string userId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserId == userId && l.State == StudioClientLink.PENDING, CancellationToken.None);
        if (row is not null)
        {
            _db.StudioClientLinks.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Looks for the studio client of a user after an attempt whose outcome is unknown: first under the key we sent, then —
    /// because Mindbody may assign its own id — by the eShop email (and the name, when it is known).
    /// </summary>
    private async Task<string?> FindClientAsync(string newId, string? email, string? firstName, string? lastName, CancellationToken ct)
    {
        var byKey = await _mb.ReadAsync(t => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = t,
            RequestClientIDs = [newId],
            RequestIncludeInactive = true
        }, cancellationToken: ct), ct);
        var hit = byKey.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id;
        if (hit is not null || string.IsNullOrWhiteSpace(email)) return hit;

        var (clients, complete) = await _mb.ReadAllAsync<ClientWithSuspensionInfo>(async (t, limit, offset) =>
        {
            var r = await _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct);
            return (r.Clients, r.PaginationResponse);
        }, ct);
        var matches = clients.Where(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(firstName) || string.Equals(c.FirstName, firstName, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(lastName) || string.Equals(c.LastName, lastName, StringComparison.OrdinalIgnoreCase))).ToList();
        if (matches.Count == 1) return matches[0].Id;
        if (matches.Count == 0 && !complete)
            throw new MindbodyCallException(504, "mindbody_incomplete", "Could not confirm your registration with the studio; it is safe to send the request again.", true, null);
        return null;
    }

    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation"
    };

    private async Task<AddClientRequest> BuildClientAsync(ApplicationUser user, StudioRegistration r, SiteClock clock, string newId, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("homeLocationId", r.HomeLocationId is not null);
        Need("firstName", !string.IsNullOrWhiteSpace(r.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(r.LastName));
        Need("addressLine1", !string.IsNullOrWhiteSpace(r.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(r.City));
        Need("state", !string.IsNullOrWhiteSpace(r.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(r.PostalCode));
        Need("dateOfBirth", r.DateOfBirth is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(r.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(r.ReferredBy));
        if (missing.Count > 0)
            throw new StudioException(422, "registration_required",
                "The first booking needs the new-client details; missing: " + string.Join(", ", missing) + ".");

        if (r.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(422, "invalid_date_of_birth", "'dateOfBirth' cannot be in the future.");

        var locations = await _catalog.GetLocationsAsync(ct);
        var location = locations.FirstOrDefault(l => l.Id == r.HomeLocationId);
        if (location is null)
            throw new StudioException(422, "invalid_home_location", $"There is no studio location {r.HomeLocationId}. Choose one of: " +
                string.Join(", ", locations.Select(l => $"{l.Id} ({l.Name})")) + ".");

        var referrals = await _catalog.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(x => string.Equals(x, r.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(422, "invalid_referral", "'referredBy' must be one of: " + string.Join(", ", referrals) + ".");

        var unsupported = (await _catalog.GetRequiredClientFieldsAsync(ct)).Where(f => !Supported.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "unsupported_required_field", "The studio requires details this app cannot collect: " + string.Join(", ", unsupported) + ".");
        if (string.IsNullOrWhiteSpace(user.Email) && (await _catalog.GetRequiredClientFieldsAsync(ct)).Contains("Email", StringComparer.OrdinalIgnoreCase))
            throw new StudioException(422, "email_required", "Your account has no email address, which the studio requires.");

        return new AddClientRequest
        {
            FirstName = r.FirstName!.Trim(),
            LastName = r.LastName!.Trim(),
            Email = user.Email,
            AddressLine1 = r.AddressLine1!.Trim(),
            City = r.City!.Trim(),
            State = r.State!.Trim(),
            PostalCode = r.PostalCode!.Trim(),
            MobilePhone = r.MobilePhone!.Trim(),
            ReferredBy = referral,
            // a calendar date: midnight, labelled UTC so no zone conversion can move it to another day
            BirthDate = new DateTimeOffset(r.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            HomeLocation = new Location { Id = location.Id },
            NewId = newId
        };
    }

    // ------------------------------------------------------------------ 3b. book a class (also 6)

    public Task<StudioBookingDto> BookClassAsync(string? userName, int? classId, StudioRegistration reg, bool byStaff, CancellationToken ct) => Bounded(async token =>
    {
        if (classId is null) throw new StudioException(400, "class_required", "'classId' is required.");
        var user = await RequireUserAsync(userName, byStaff);
        var clock = await _catalog.GetClockAsync(token);
        var clientId = await EnsureClientAsync(user, reg, token);
        var key = classId.Value.ToString(CultureInfo.InvariantCulture);

        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserId == user.Id && b.Kind == StudioBooking.CLASS && b.TargetKey == key, CancellationToken.None);
        if (row is { State: StudioBooking.BOOKED }) return Dto(row, clock, true);
        if (row is { State: StudioBooking.CANCELLING })
            throw new StudioException(409, "cancel_in_progress", "This booking is being cancelled.");

        Class? cls = null;
        if (row is null || row.State == StudioBooking.CANCELLED)
        {
            cls = await FindClassAsync(classId.Value, clock, token);
            var now = DateTimeOffset.UtcNow;
            if (cls is null || cls.StartDateTime is null || cls.EndDateTime is null || cls.IsCanceled == true)
                throw new StudioException(404, "class_not_found", $"There is no class {classId} on the studio's timetable.");
            if (byStaff)
            {
                if (cls.EndDateTime <= now) throw new StudioException(409, "class_over", "That class has already finished.");
                if (!HasRoom(cls)) throw new StudioException(409, "class_full", "That class is full.");
            }
            else if (!IsAttendable(cls, now))
            {
                throw new StudioException(409, "class_not_bookable", HasRoom(cls) ? "That class cannot be booked." : "That class is full.");
            }
        }

        // claim
        if (row is null)
        {
            row = new StudioBooking
            {
                UserId = user.Id, Kind = StudioBooking.CLASS, TargetKey = key, ClassId = classId, MindbodyClientId = clientId,
                StartUtc = cls!.StartDateTime!.Value.ToUniversalTime(), EndUtc = cls.EndDateTime!.Value.ToUniversalTime()
            };
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (IsClaimConflict(ex))
            {
                return await ResolveLostClaimAsync(user.Id, StudioBooking.CLASS, key, clock, token);
            }
        }
        else
        {
            var wasCancelled = row.State == StudioBooking.CANCELLED;
            if (wasCancelled)
            {
                row.MindbodyId = null;
                row.StartUtc = cls!.StartDateTime!.Value.ToUniversalTime();
                row.EndUtc = cls.EndDateTime!.Value.ToUniversalTime();
            }
            row.MindbodyClientId = clientId;
            row.State = StudioBooking.PENDING;
            if (!await TryUpdateAsync(row))
                return await ResolveLostClaimAsync(user.Id, StudioBooking.CLASS, key, clock, token);

            if (!wasCancelled)
            {
                // an earlier attempt left this pending: see whether it reached Mindbody before sending anything again
                var visit = await FindClassVisitAsync(row, token);
                if (visit is not null) return await RecordBookedAsync(row, visit.Id, clock);
            }
        }

        // SDK call
        try
        {
            var response = await _mb.WriteAsync(t => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId.Value,
                    RequirePayment = false,
                    Waitlist = false,
                    SendEmail = false,
                    BookAsDropIn = true
                }
            }, cancellationToken: token), token);

            if (response.Visit?.WaitlistEntryId is not null)
            {
                // we never ask for the waiting list; refuse rather than report a booking that is not one
                await ReleaseBookingClaimAsync(row);
                throw new StudioException(409, "class_full", "That class is full.");
            }
            return await RecordBookedAsync(row, response.Visit?.Id, clock);
        }
        catch (MindbodyCallException ex)
        {
            // settle the outcome: is the client in the class?
            ClientVisit? visit = null;
            try { visit = await FindClassVisitAsync(row, token); }
            catch (StudioException) { _logger.LogWarning("Could not confirm whether booking {Booking} reached Mindbody; it stays pending", row.BookingId); }
            if (visit is not null) return await RecordBookedAsync(row, visit.Id, clock);
            if (!ex.Unknown) await ReleaseBookingClaimAsync(row);
            throw;
        }
    }, ct);

    private async Task<Class?> FindClassAsync(int classId, SiteClock clock, CancellationToken ct)
    {
        var today = clock.Today(DateTimeOffset.UtcNow);
        var (items, complete) = await ReadClassesAsync(clock, today, today.AddDays(90), [classId], ct);
        var match = items.FirstOrDefault(c => c.Id == classId);
        if (match is null && !complete)
            throw new MindbodyCallException(502, "mindbody_incomplete", "The studio's timetable could not be read completely.", false, null);
        return match;
    }

    private sealed record ClientVisit(long? Id);

    /// <summary>Looks for the visit of the booking's client in its class in Mindbody; null when it is not there.</summary>
    private async Task<ClientVisit?> FindClassVisitAsync(StudioBooking row, CancellationToken ct)
    {
        var start = row.StartUtc ?? DateTimeOffset.UtcNow;
        var (visits, complete) = await _mb.ReadAllAsync<VisitWithWaitlistInfo>(async (t, limit, offset) =>
        {
            var r = await _mb.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestClientId = row.MindbodyClientId,
                RequestStartDate = start.AddDays(-1),
                RequestEndDate = start.AddDays(1),
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct);
            return (r.Visits, r.PaginationResponse);
        }, ct);

        var match = visits.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true);
        if (match is null && !complete)
            throw new MindbodyCallException(504, "mindbody_incomplete", "Could not confirm the booking with the studio; it is safe to send the request again.", true, null);
        return match is null ? null : new ClientVisit(match.Id);
    }

    private async Task<StudioBookingDto> RecordBookedAsync(StudioBooking row, long? mindbodyId, SiteClock clock)
    {
        row.State = StudioBooking.BOOKED;
        row.MindbodyId = mindbodyId ?? row.MindbodyId;
        row.Version = Guid.NewGuid();
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Studio booking {Booking} ({Kind}) booked; Mindbody id {MindbodyId}", row.BookingId, row.Kind, row.MindbodyId);
        return Dto(row, clock, false);
    }

    private static StudioBookingDto Dto(StudioBooking b, SiteClock clock, bool already) =>
        new(b.BookingId, b.Kind, b.State.ToLowerInvariant(),
            b.StartUtc is { } s ? Iso(clock.ToLocal(s)) : null, b.EndUtc is { } e ? Iso(clock.ToLocal(e)) : null, already);

    /// <summary>A conditional update on the booking row; false when another request changed it first.</summary>
    private async Task<bool> TryUpdateAsync(StudioBooking row)
    {
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseBookingClaimAsync(StudioBooking row)
    {
        _db.ChangeTracker.Clear();
        var current = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.UserId == row.UserId && b.Kind == row.Kind && b.TargetKey == row.TargetKey, CancellationToken.None);
        if (current is null || current.State != StudioBooking.PENDING) return;
        // keep the row (and its booking id) when it once held a booking: mark it cancelled so a later booking can reuse it
        current.State = StudioBooking.CANCELLED;
        current.MindbodyId = null;
        current.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// Another request took the claim first: wait for it to finish (it is the same booking) and answer from what it recorded,
    /// so a double-submit sees success rather than a conflict.
    /// </summary>
    private async Task<StudioBookingDto> ResolveLostClaimAsync(string userId, string kind, string key, SiteClock clock, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            _db.ChangeTracker.Clear();
            var winner = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.UserId == userId && b.Kind == kind && b.TargetKey == key, CancellationToken.None);
            if (winner is { State: StudioBooking.BOOKED }) return Dto(winner, clock, true);
            if (winner is null or { State: StudioBooking.CANCELLED or StudioBooking.CANCELLING }) break;
            await Task.Delay(250, ct);
        }
        throw new StudioException(409, "booking_in_progress", "This booking is being processed; send the request again in a moment.");
    }

    // ------------------------------------------------------------------ 3c. book a session

    public Task<StudioBookingDto> BookAppointmentAsync(string? userName, BookAppointmentBody body, CancellationToken ct) => Bounded(async token =>
    {
        if (body.SessionTypeId is null) throw new StudioException(400, "session_type_required", "'sessionTypeId' is required.");
        if (body.LocationId is null) throw new StudioException(400, "location_required", "'locationId' is required.");
        if (body.StaffId is null) throw new StudioException(400, "staff_required", "'staffId' is required.");
        if (body.StartTime is null) throw new StudioException(400, "start_required", "'startTime' is required (ISO-8601 with its UTC offset).");

        var user = await RequireUserAsync(userName, false);
        var clock = await _catalog.GetClockAsync(token);
        var start = body.StartTime.Value;
        var key = $"{body.SessionTypeId}:{body.StaffId}:{start.UtcDateTime:yyyyMMdd'T'HHmm'Z'}";

        var clientId = await EnsureClientAsync(user, body, token);
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserId == user.Id && b.Kind == StudioBooking.APPOINTMENT && b.TargetKey == key, CancellationToken.None);
        if (row is { State: StudioBooking.BOOKED }) return Dto(row, clock, true);
        if (row is { State: StudioBooking.CANCELLING })
            throw new StudioException(409, "cancel_in_progress", "This booking is being cancelled.");

        var type = await RequireAppointmentTypeAsync(body.SessionTypeId.Value, token);
        var length = SessionLength(type);
        var end = start.AddMinutes(length);

        if (row is null || row.State == StudioBooking.CANCELLED)
            await ValidateAppointmentAsync(body, start, length, clock, token);

        if (row is null)
        {
            row = new StudioBooking
            {
                UserId = user.Id, Kind = StudioBooking.APPOINTMENT, TargetKey = key, SessionTypeId = body.SessionTypeId, StaffId = body.StaffId,
                MindbodyClientId = clientId, StartUtc = start.ToUniversalTime(), EndUtc = end.ToUniversalTime()
            };
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (IsClaimConflict(ex))
            {
                return await ResolveLostClaimAsync(user.Id, StudioBooking.APPOINTMENT, key, clock, token);
            }
        }
        else
        {
            var wasCancelled = row.State == StudioBooking.CANCELLED;
            if (wasCancelled) row.MindbodyId = null;
            row.MindbodyClientId = clientId;
            row.State = StudioBooking.PENDING;
            if (!await TryUpdateAsync(row))
                return await ResolveLostClaimAsync(user.Id, StudioBooking.APPOINTMENT, key, clock, token);
            if (!wasCancelled)
            {
                var existing = await FindAppointmentAsync(row, null, token);
                if (existing is not null) return await RecordBookedAsync(row, existing.Id, clock);
            }
        }

        try
        {
            var response = await _mb.WriteAsync(t => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = body.LocationId.Value,
                    SessionTypeId = body.SessionTypeId,
                    StaffId = body.StaffId,
                    // Mindbody reads the appointment's UTC time as the studio's wall-clock time, so the wall-clock time goes out labelled UTC
                    StartDateTime = WallAsUtc(clock.ToLocal(start)),
                    EndDateTime = WallAsUtc(clock.ToLocal(end)),
                    ApplyPayment = false,
                    SendEmail = false
                }
            }, cancellationToken: token), token);
            return await RecordBookedAsync(row, response.Appointment?.Id, clock);
        }
        catch (MindbodyCallException ex)
        {
            Appointment? found = null;
            try { found = await FindAppointmentAsync(row, null, token); }
            catch (StudioException) { _logger.LogWarning("Could not confirm whether booking {Booking} reached Mindbody; it stays pending", row.BookingId); }
            if (found is not null) return await RecordBookedAsync(row, found.Id, clock);
            if (!ex.Unknown) await ReleaseBookingClaimAsync(row);
            throw;
        }
    }, ct);

    private static DateTimeOffset WallAsUtc(DateTimeOffset local) =>
        new(DateTime.SpecifyKind(local.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    private async Task ValidateAppointmentAsync(BookAppointmentBody body, DateTimeOffset start, int length, SiteClock clock, CancellationToken ct)
    {
        if (start <= DateTimeOffset.UtcNow)
            throw new StudioException(409, "session_in_past", "That session time has already passed.");

        var local = clock.ToLocal(start);
        var grid = await _catalog.GetSessionGridAsync(body.SessionTypeId!.Value, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(local.DateTime)))
            throw new StudioException(409, "not_a_session_time", "That is not a time a session of this type can start; see the session times.");

        var locations = await _catalog.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != body.LocationId))
            throw new StudioException(404, "location_not_found", $"There is no studio location {body.LocationId}.");

        var day = DateOnly.FromDateTime(local.DateTime);
        var r = await _mb.ReadAsync(t => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = t,
            RequestSessionTypeIds = [body.SessionTypeId.Value],
            RequestStaffIds = [body.StaffId!.Value],
            RequestLocationIds = [body.LocationId!.Value],
            RequestStartDate = clock.At(day, new TimeOnly(0, 0)),
            RequestEndDate = clock.At(day, new TimeOnly(23, 59)),
            RequestLimit = 100
        }, cancellationToken: ct), ct);

        var items = r.Availabilities ?? new List<Availability>();
        var total = r.PaginationResponse?.TotalResults;
        var free = items.Any(a =>
        {
            if (a.Staff?.Id != body.StaffId || a.Location?.Id != body.LocationId || a.StartDateTime is not { } raw) return false;
            var from = clock.FromWall(raw);
            var lastStart = a.BookableEndDateTime is { } be ? clock.FromWall(be)
                : a.EndDateTime is { } en ? clock.FromWall(en).AddMinutes(-length) : from;
            return from <= start && start <= lastStart;
        });
        if (!free)
        {
            if (total is { } t && t > items.Count)
                throw new MindbodyCallException(502, "mindbody_incomplete", "The trainer's availability could not be read completely.", false, null);
            throw new StudioException(409, "trainer_not_free", "That trainer is not free for that session at that time.");
        }
    }

    private async Task<Appointment?> FindAppointmentAsync(StudioBooking row, long? appointmentId, CancellationToken ct)
    {
        var start = row.StartUtc ?? DateTimeOffset.UtcNow;
        var clock = await _catalog.GetClockAsync(ct);
        var (items, complete) = await _mb.ReadAllAsync<Appointment>(async (t, limit, offset) =>
        {
            var r = await _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestClientId = row.MindbodyClientId,
                RequestStaffIds = row.StaffId is { } sid ? new List<long> { sid } : null,
                RequestAppointmentIds = appointmentId is { } aid ? new List<int> { checked((int)aid) } : null,
                RequestStartDate = start.AddDays(-1),
                RequestEndDate = start.AddDays(1),
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct);
            return (r.Appointments, r.PaginationResponse);
        }, ct);

        var match = items.FirstOrDefault(a =>
            (appointmentId is null
                ? a.SessionTypeId == row.SessionTypeId && a.StaffId == row.StaffId && a.StartDateTime is { } asd && clock.FromWall(asd).UtcDateTime == row.StartUtc?.UtcDateTime
                : a.Id == appointmentId)
            && !IsCancelled(a));
        if (match is null && !complete)
            throw new MindbodyCallException(504, "mindbody_incomplete", "Could not confirm the booking with the studio; it is safe to send the request again.", true, null);
        return match;
    }

    private static bool IsCancelled(Appointment a)
    {
        var s = a.Status?.ToString();
        return string.Equals(s, "Cancelled", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "LateCancelled", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioBookingDto> CancelAsync(string? userName, string kind, Guid bookingId, CancellationToken ct) => Bounded(async token =>
    {
        var user = await RequireUserAsync(userName, false);
        var clock = await _catalog.GetClockAsync(token);
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingId == bookingId && b.UserId == user.Id && b.Kind == kind, CancellationToken.None);
        if (row is null) throw new StudioException(404, "booking_not_found", "There is no such booking.");

        switch (row.State)
        {
            case StudioBooking.CANCELLED:
                return Dto(row, clock, true);
            case StudioBooking.PENDING:
                throw new StudioException(409, "booking_pending", "This booking is not confirmed yet; try again in a moment.");
            case StudioBooking.BOOKED:
                row.State = StudioBooking.CANCELLING;
                if (!await TryUpdateAsync(row))
                    return await WaitForCancelAsync(bookingId, clock, token);
                break;
            case StudioBooking.CANCELLING:
                // an earlier cancel did not finish: see whether it went through
                if (await IsGoneAsync(row, token)) return await RecordCancelledAsync(row, clock);
                if (!await TryUpdateAsync(row))
                    return await WaitForCancelAsync(bookingId, clock, token);
                break;
        }

        try
        {
            if (kind == StudioBooking.CLASS)
            {
                await _mb.WriteAsync(t => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = row.ClassId!.Value,
                        ClientId = row.MindbodyClientId,
                        VisitId = row.MindbodyId is { } v && v <= int.MaxValue ? (int)v : null,
                        LateCancel = false,
                        SendEmail = false
                    }
                }, cancellationToken: token), token);
            }
            else
            {
                if (row.MindbodyId is null) throw new StudioException(409, "booking_unknown", "This booking cannot be cancelled here.");
                await _mb.WriteAsync(t => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = row.MindbodyId.Value, Execute = "cancel", SendEmail = false }
                }, cancellationToken: token), token);
            }
            return await RecordCancelledAsync(row, clock);
        }
        catch (MindbodyCallException ex)
        {
            // settle the outcome: is the booking still there?
            var gone = false;
            var read = false;
            try { gone = await IsGoneAsync(row, token); read = true; }
            catch (StudioException) { _logger.LogWarning("Could not confirm whether cancellation of {Booking} reached Mindbody", row.BookingId); }
            if (gone) return await RecordCancelledAsync(row, clock);
            if (read && !ex.Unknown)
            {
                // refused and still booked: put it back
                _db.ChangeTracker.Clear();
                var current = await _db.StudioBookings.FirstAsync(b => b.BookingId == bookingId, CancellationToken.None);
                current.State = StudioBooking.BOOKED;
                await TryUpdateAsync(current);
            }
            throw;
        }
    }, ct);

    /// <summary>Another request is cancelling the same booking: wait for it and answer from its result.</summary>
    private async Task<StudioBookingDto> WaitForCancelAsync(Guid bookingId, SiteClock clock, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            _db.ChangeTracker.Clear();
            var now = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingId == bookingId, CancellationToken.None);
            if (now is { State: StudioBooking.CANCELLED }) return Dto(now, clock, true);
            if (now is not { State: StudioBooking.CANCELLING }) break;
            await Task.Delay(250, ct);
        }
        throw new StudioException(409, "cancel_in_progress", "This booking is being cancelled; try again in a moment.");
    }

    private async Task<bool> IsGoneAsync(StudioBooking row, CancellationToken ct)
    {
        if (row.Kind == StudioBooking.CLASS)
        {
            var visit = await FindClassVisitAsync(row, ct);
            return visit is null;
        }
        if (row.MindbodyId is null) return false;
        var start = row.StartUtc ?? DateTimeOffset.UtcNow;
        var r = await _mb.ReadAsync(t => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = t,
            RequestAppointmentIds = [checked((int)row.MindbodyId.Value)],
            RequestStartDate = start.AddDays(-1),
            RequestEndDate = start.AddDays(1)
        }, cancellationToken: ct), ct);
        var appt = r.Appointments?.FirstOrDefault(a => a.Id == row.MindbodyId);
        return appt is null || IsCancelled(appt);
    }

    private async Task<StudioBookingDto> RecordCancelledAsync(StudioBooking row, SiteClock clock)
    {
        _db.ChangeTracker.Clear();
        var current = await _db.StudioBookings.FirstAsync(b => b.BookingId == row.BookingId, CancellationToken.None);
        current.State = StudioBooking.CANCELLED;
        current.Version = Guid.NewGuid();
        current.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Studio booking {Booking} ({Kind}) cancelled", current.BookingId, current.Kind);
        return Dto(current, clock, false);
    }
}
