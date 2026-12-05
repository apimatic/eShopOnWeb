using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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

/// <summary>Studio features on top of Mindbody. Identity and role come from the caller (JWT).</summary>
public class StudioService
{
    /// <summary>Everything one request does, including every Mindbody call and retry, must finish in this time.</summary>
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private const int MaxRangeDays = 366;
    private const int TimetableDays = 92;

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    // ------------------------------------------------------------ time

    private static DateTimeOffset InSite(DateTimeOffset wire, TimeZoneInfo zone)
    {
        // Mindbody sends site-local wall-clock times without an offset; the SDK attaches an arbitrary
        // offset. Only the wall-clock part is meaningful: attach the studio's real offset for that date.
        var wall = DateTime.SpecifyKind(wire.DateTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static DateOnly Today(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    public static bool TryParseDate(string? text, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;
        // also accept a full ISO-8601 date-time and use its date
        if (DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            date = DateOnly.FromDateTime(dto.DateTime);
            return true;
        }
        return false;
    }

    private static (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var f = from ?? (to is { } t0 && t0 < today ? t0 : today);
        var t = to ?? f.AddDays(7);
        if (from is null && to is null) { f = today; t = today.AddDays(7); }
        if (t < f) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MaxRangeDays)
            throw StudioException.BadRequest($"The range must not be longer than {MaxRangeDays} days.");
        return (f, t);
    }

    // --------------------------------------------------------- classes

    private static bool IsAttendable(Class c, DateTimeOffset startInSite, DateTimeOffset nowInSite)
    {
        if (c.Active != true || c.IsCanceled == true || c.IsAvailable == false) return false;
        if (startInSite.DateTime <= nowInSite.DateTime) return false;
        if (c.WebCapacity is <= 0) return false;
        if (c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max) return false;
        if (c.WebCapacity is { } web && c.WebBooked is { } webBooked && webBooked >= web) return false;
        return true;
    }

    public async Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct0)
    {
        using var cts = Budget(ct0);
        var ct = cts.Token;
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = Today(zone);
        var (f, t) = Range(from, to, today);
        var nowSite = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);

        var page = await _mb.GetClassesAsync(f, t, null, hideCanceled: true, schedulingWindow: true, ct);
        var list = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
        foreach (var c in page.Items)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
            var start = InSite(c.StartDateTime.Value, zone);
            var end = InSite(c.EndDateTime.Value, zone);
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < f || day > t || !IsAttendable(c, start, nowSite)) continue;
            var left = c.WebCapacity is { } w ? Math.Max(0, w - (c.WebBooked ?? 0)) : (int?)null;
            list.Add((start, new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, Iso(start), Iso(end),
                c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, c.MaxCapacity, left)));
        }
        var ordered = list.OrderBy(x => x.Start.UtcDateTime).Select(x => x.Dto).ToList();
        return new StudioClassListDto(ordered, page.IsComplete, page.TotalResults);
    }

    /// <summary>Looks the class up in the timetable; the date is not known, so a wide window is searched.</summary>
    private async Task<(Class Class, DateTimeOffset Start, DateTimeOffset End, TimeZoneInfo Zone)> FindClassAsync(
        int classId, bool forShopper, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = Today(zone);
        var page = await _mb.GetClassesAsync(today.AddDays(-1), today.AddDays(TimetableDays), [classId],
            hideCanceled: true, schedulingWindow: forShopper, ct);
        var c = page.Items.FirstOrDefault(x => x.Id == classId);
        if (c is null || c.StartDateTime is null || c.EndDateTime is null)
        {
            if (!page.IsComplete)
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The timetable could not be read completely.");
            throw StudioException.NotFound("That class is not in the timetable.");
        }
        var start = InSite(c.StartDateTime.Value, zone);
        var end = InSite(c.EndDateTime.Value, zone);
        var nowSite = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        if (c.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (start.DateTime <= nowSite.DateTime) throw StudioException.Conflict("That class has already started.");
        if (forShopper && !IsAttendable(c, start, nowSite))
            throw StudioException.Conflict("That class is not open for booking.");
        return (c, start, end, zone);
    }

    // ----------------------------------------------------------- slots

    private async Task<SessionType> FindAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        var type = types.Items.FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null)
        {
            if (!types.IsComplete)
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The session types could not be read completely.");
            throw StudioException.NotFound("Unknown session type.");
        }
        if (type.Type != MindbodyPublicApi.Models.Enums.Type1.Appointment)
            throw StudioException.BadRequest("That session type is not a one-to-one session.");
        return type;
    }

    private static TimeOnly? ParseTimeOfDay(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return TimeOnly.FromDateTime(dt);
        return null;
    }

    public async Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct0)
    {
        using var cts = Budget(ct0);
        var ct = cts.Token;
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxRangeDays)
            throw StudioException.BadRequest($"The range must not be longer than {MaxRangeDays} days.");

        var type = await FindAppointmentTypeAsync(sessionTypeId, ct);
        var zone = await _mb.GetSiteZoneAsync(ct);
        var response = await _mb.GetActiveSessionTimesAsync(sessionTypeId, ct);

        // SessionTypeActiveSessionTimes is not paged, so it is the complete list for the type.
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)
            ?.ActiveSessionTimes ?? response.ActiveSessionTimes ?? [];
        var times = new List<TimeOnly>();
        foreach (var s in raw)
        {
            var t = ParseTimeOfDay(s) ??
                    throw new StudioException(HttpStatusCode.BadGateway, "The studio returned a session time that could not be read.");
            times.Add(t);
        }
        times = times.Distinct().OrderBy(x => x).ToList();
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var wall = day.ToDateTime(tod);
                if (zone.IsInvalidTime(wall)) continue;
                var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                var end = TimeZoneInfo.ConvertTime(start.Add(length), zone);
                slots.Add(new StudioSlotDto(Iso(start), Iso(end)));
            }
        }
        return new StudioSlotListDto(sessionTypeId, slots, true);
    }

    // --------------------------------------------------------- trainers

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct0)
    {
        using var cts = Budget(ct0);
        var page = await _mb.GetStaffAsync(cts.Token);
        var trainers = page.Items
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.AppointmentInstructor, s.ClassTeacher, s.Active))
            .ToList();
        return new StudioTrainerListDto(trainers, page.IsComplete, page.TotalResults);
    }

    // ---------------------------------------------------------- clients

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private sealed record ValidDetails(int HomeLocationId, string First, string Last, string Email, string Address,
        string City, string State, string Postal, DateOnly Birth, string Mobile, string Referral);

    private async Task<ValidDetails> ValidateDetailsAsync(ApplicationUser user, NewClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, bool ok) { if (!ok) missing.Add(name); }
        Need("homeLocationId", d?.HomeLocationId is not null);
        Need("addressLine1", Clean(d?.AddressLine1) is not null);
        Need("city", Clean(d?.City) is not null);
        Need("state", Clean(d?.State) is not null);
        Need("postalCode", Clean(d?.PostalCode) is not null);
        Need("birthDate", d?.BirthDate is not null);
        Need("mobilePhone", Clean(d?.MobilePhone) is not null);
        Need("referredBy", Clean(d?.ReferredBy) is not null);
        if (missing.Count > 0)
            throw StudioException.BadRequest(
                "A first booking needs these client details: " + string.Join(", ", missing) + ".");

        if (!TryParseDate(d!.BirthDate, out var birth) || birth > DateOnly.FromDateTime(DateTime.UtcNow))
            throw StudioException.BadRequest("birthDate must be a past date in the form yyyy-MM-dd.");
        var email = Clean(user.Email);
        if (email is null) throw StudioException.BadRequest("Your account has no email address, which the studio requires.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (locations.Items.All(l => l.Id != d.HomeLocationId))
        {
            if (!locations.IsComplete)
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio locations could not be read completely.");
            throw StudioException.BadRequest("homeLocationId is not one of the studio's locations.");
        }
        var referral = (await _mb.GetReferralTypesAsync(ct))
            .FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("referredBy is not one of the studio's referral types.");

        var local = email.Split('@')[0];
        var first = Clean(d.FirstName) ?? (local.Length > 0 ? local : user.UserName ?? "Shopper");
        var last = Clean(d.LastName) ?? "Shopper";
        return new ValidDetails(d.HomeLocationId!.Value, first, last, email, d.AddressLine1!.Trim(), d.City!.Trim(),
            d.State!.Trim(), d.PostalCode!.Trim(), birth, d.MobilePhone!.Trim(), referral);
    }

    private void Detach(object entity) => _db.Entry(entity).State = EntityState.Detached;

    /// <summary>
    /// The shopper's Mindbody client, created once. The primary key of the StudioClient row is the claim:
    /// the first caller creates the client, every other caller waits for that row to become ready.
    /// </summary>
    private async Task<StudioClient> EnsureClientAsync(ApplicationUser user, NewClientDetails? details, CancellationToken ct)
    {
        var key = StudioBooking.KeyOf(user.UserName!);
        var deadline = DateTime.UtcNow + ClaimWait;
        while (true)
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key, ct);
            if (row is { Status: StudioClient.StatusReady }) return row;

            if (row is null)
            {
                var valid = await ValidateDetailsAsync(user, details, ct);
                var claim = new StudioClient { UserKey = key, UserName = user.UserName!, HomeLocationId = valid.HomeLocationId };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    Detach(claim); // another request holds the claim
                    continue;
                }
                return await CreateClientAsync(claim, valid, ct);
            }

            if (DateTime.UtcNow - row.CreatedUtc > StaleClaim)
            {
                // The creator died before finishing; free the claim and go again (creation re-checks duplicates).
                try
                {
                    _db.StudioClients.Remove(row);
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    Detach(row);
                }
                continue;
            }
            Detach(row);
            if (DateTime.UtcNow > deadline)
                throw StudioException.Conflict("Your studio account is still being set up; try again shortly.");
            await Task.Delay(250, ct);
        }
    }

    private async Task<StudioClient> CreateClientAsync(StudioClient claim, ValidDetails v, CancellationToken ct)
    {
        try
        {
            string? id; long? uid;
            var existing = (await _mb.GetClientDuplicatesAsync(v.First, v.Last, v.Email, ct)).FirstOrDefault(c =>
                !string.IsNullOrEmpty(c.Id) && string.Equals(c.Email, v.Email, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                id = existing.Id; uid = existing.UniqueId;
            }
            else
            {
                var response = await _mb.AddClientAsync(new AddClientRequest
                {
                    FirstName = v.First,
                    LastName = v.Last,
                    Email = v.Email,
                    AddressLine1 = v.Address,
                    City = v.City,
                    State = v.State,
                    PostalCode = v.Postal,
                    BirthDate = new DateTimeOffset(v.Birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = v.Mobile,
                    ReferredBy = v.Referral,
                    HomeLocation = new Location { Id = v.HomeLocationId }
                }, ct);
                id = response.Client?.Id; uid = response.Client?.UniqueId;
            }
            if (string.IsNullOrEmpty(id))
                throw new StudioException(HttpStatusCode.BadGateway, "The studio did not return the new client.");
            claim.MindbodyClientId = id; claim.MindbodyUniqueId = uid;
            claim.Status = StudioClient.StatusReady; claim.Version++;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Studio client created for {User} at location {Location}", claim.UserName, claim.HomeLocationId);
            return claim;
        }
        catch (MindbodyUnknownOutcomeException)
        {
            // AddClient may have been applied. Look for the client; if it is there, adopt it.
            try
            {
                var found = (await _mb.GetClientDuplicatesAsync(v.First, v.Last, v.Email, ct)).FirstOrDefault(c =>
                    !string.IsNullOrEmpty(c.Id) && string.Equals(c.Email, v.Email, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    claim.MindbodyClientId = found.Id; claim.MindbodyUniqueId = found.UniqueId;
                    claim.Status = StudioClient.StatusReady; claim.Version++;
                    await _db.SaveChangesAsync(ct);
                    return claim;
                }
                await ReleaseClientAsync(claim);
            }
            catch (StudioException)
            {
                // Still unknown: keep the claim; the next request settles it once it is stale.
            }
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.");
        }
        catch (StudioException)
        {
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
        catch (DbUpdateException) { Detach(claim); }
    }

    private async Task<ApplicationUser> FindUserAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        return user ?? throw StudioException.NotFound("Unknown shopper.");
    }

    // --------------------------------------------------------- bookings

    private static StudioBookingDto ToDto(StudioBooking b) => new(b.Id, b.Kind, b.Status, b.ClassId, b.SessionTypeId,
        b.StaffId, b.LocationId, b.StartTime, b.EndTime);

    /// <summary>
    /// Claims the booking before Mindbody is called. Returns the row and whether the caller owns it
    /// (and must make the Mindbody call). An already-completed booking is returned as is, so a request the
    /// app sends again after a timeout gets the same success.
    /// </summary>
    private async Task<(StudioBooking Row, bool Owner)> ClaimBookingAsync(StudioBooking proposed, Func<StudioBooking, CancellationToken, Task<bool>> existsInMindbody, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ClaimWait;
        while (true)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == proposed.Id, ct);
            if (row is null)
            {
                _db.StudioBookings.Add(proposed);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (proposed, true);
                }
                catch (DbUpdateException)
                {
                    Detach(proposed);
                    continue;
                }
            }

            if (row.Status == StudioBooking.StatusActive) return (row, false);

            var free = row.Status == StudioBooking.StatusCancelled;
            if (!free && DateTime.UtcNow - row.UpdatedUtc > StaleClaim)
            {
                // An earlier request died half-way (pending, unknown or cancelling): ask Mindbody what is there.
                if (await existsInMindbody(row, ct))
                {
                    row.Status = StudioBooking.StatusActive; row.Version++; row.UpdatedUtc = DateTime.UtcNow;
                    try { await _db.SaveChangesAsync(ct); return (row, false); }
                    catch (DbUpdateConcurrencyException) { Detach(row); continue; }
                }
                free = true;
            }

            if (free)
            {
                // Free to book (again): take the row over with a versioned write.
                Reset(row, proposed);
                row.Status = StudioBooking.StatusPending;
                row.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (row, true);
                }
                catch (DbUpdateConcurrencyException)
                {
                    Detach(row);
                    continue;
                }
            }

            Detach(row);
            if (DateTime.UtcNow > deadline)
                throw StudioException.Conflict("That booking is already being processed; try again shortly.");
            await Task.Delay(250, ct);
        }
    }

    private static void Reset(StudioBooking row, StudioBooking p)
    {
        row.MindbodyClientId = p.MindbodyClientId; row.StaffId = p.StaffId; row.LocationId = p.LocationId;
        row.StartTime = p.StartTime; row.EndTime = p.EndTime; row.StartUtc = p.StartUtc;
        row.VisitId = null; row.AppointmentId = null; row.UpdatedUtc = DateTime.UtcNow;
    }

    private async Task ReleaseBookingAsync(StudioBooking row)
    {
        try
        {
            _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException) { Detach(row); }
    }

    private async Task SaveAsync(StudioBooking row, string status, CancellationToken ct)
    {
        row.Status = status; row.Version++; row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static bool NotCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled != true && v.AppointmentStatus != AppointmentStatus.Cancelled &&
        v.AppointmentStatus != AppointmentStatus.LateCancelled;

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, CancellationToken ct) =>
        (await _mb.GetClientScheduleAsync(clientId, DateOnly.FromDateTime(start.DateTime), ct))
        .FirstOrDefault(v => v.ClassId == classId && NotCancelled(v));

    private async Task<VisitWithWaitlistInfo?> FindAppointmentVisitAsync(string clientId, DateTime wallStart, long? staffId,
        long? appointmentId, CancellationToken ct) =>
        (await _mb.GetClientScheduleAsync(clientId, DateOnly.FromDateTime(wallStart), ct))
        .FirstOrDefault(v => v.AppointmentId is > 0 && NotCancelled(v) &&
                             (appointmentId is { } a ? v.AppointmentId == a
                                 : v.StartDateTime is { } s && s.DateTime == wallStart && (staffId is null || v.StaffId == staffId)));

    private Task<bool> VisitExistsAsync(StudioBooking b, CancellationToken ct) => b.Kind == StudioBooking.KindClass
        ? FindClassVisitAsync(b.MindbodyClientId, b.ClassId!.Value, DateTimeOffset.Parse(b.StartTime, CultureInfo.InvariantCulture), ct)
            .ContinueWith(t => t.Result is not null, ct)
        : FindAppointmentVisitAsync(b.MindbodyClientId, DateTimeOffset.Parse(b.StartTime, CultureInfo.InvariantCulture).DateTime,
            b.StaffId, b.AppointmentId, ct).ContinueWith(t => t.Result is not null, ct);

    private async Task<StudioBookingDto> BookClassCoreAsync(ApplicationUser shopper, int classId, NewClientDetails? details,
        bool forShopper, CancellationToken ct)
    {
        var client = await EnsureClientAsync(shopper, details, ct);
        var (cls, start, end, _) = await FindClassAsync(classId, forShopper, ct);

        var proposed = new StudioBooking
        {
            Id = StudioBooking.IdFor(shopper.UserName!, StudioBooking.KindClass, classId.ToString(CultureInfo.InvariantCulture)),
            UserKey = StudioBooking.KeyOf(shopper.UserName!), UserName = shopper.UserName!,
            Kind = StudioBooking.KindClass, TargetKey = classId.ToString(CultureInfo.InvariantCulture),
            MindbodyClientId = client.MindbodyClientId!, ClassId = classId, LocationId = cls.Location?.Id,
            StartTime = Iso(start), EndTime = Iso(end), StartUtc = start.UtcDateTime, Status = StudioBooking.StatusPending
        };
        var (row, owner) = await ClaimBookingAsync(proposed, VisitExistsAsync, ct);
        if (!owner) return ToDto(row);

        try
        {
            var response = await _mb.AddClientToClassAsync(client.MindbodyClientId!, classId, ct);
            if (response.Visit?.WaitlistEntryId is not null && response.Visit.Id is null)
                throw StudioException.Conflict("That class is full.");
            row.VisitId = response.Visit?.Id;
            await SaveAsync(row, StudioBooking.StatusActive, ct);
            _logger.LogInformation("Booked {User} into class {ClassId} as booking {Booking}", shopper.UserName, classId, row.Id);
            return ToDto(row);
        }
        catch (MindbodyUnknownOutcomeException)
        {
            await SettleCreateAsync(row, ct);
            return ToDto(row);
        }
        catch (StudioException)
        {
            await ReleaseBookingAsync(row);
            throw;
        }
    }

    /// <summary>After a write with an unknown outcome: re-read the client's schedule and record what is there.</summary>
    private async Task SettleCreateAsync(StudioBooking row, CancellationToken ct)
    {
        bool found;
        try
        {
            var visit = row.Kind == StudioBooking.KindClass
                ? await FindClassVisitAsync(row.MindbodyClientId, row.ClassId!.Value, DateTimeOffset.Parse(row.StartTime, CultureInfo.InvariantCulture), ct)
                : await FindAppointmentVisitAsync(row.MindbodyClientId, DateTimeOffset.Parse(row.StartTime, CultureInfo.InvariantCulture).DateTime, row.StaffId, null, ct);
            found = visit is not null;
            if (visit is not null)
            {
                row.VisitId = visit.Id;
                if (row.Kind == StudioBooking.KindAppointment) row.AppointmentId = visit.AppointmentId;
            }
        }
        catch (StudioException)
        {
            // Cannot tell yet: keep the claim as 'unknown'; the next request for it settles it.
            await SaveAsync(row, StudioBooking.StatusUnknown, CancellationToken.None);
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.");
        }
        if (found)
        {
            await SaveAsync(row, StudioBooking.StatusActive, CancellationToken.None);
            return;
        }
        await ReleaseBookingAsync(row);
        throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.");
    }

    public async Task<StudioBookingDto> BookClassAsync(string userName, ClassBookingRequest request, CancellationToken ct0)
    {
        using var cts = Budget(ct0);
        var user = await FindUserAsync(userName);
        return await BookClassCoreAsync(user, request.ClassId, request, forShopper: true, cts.Token);
    }

    public async Task<StudioBookingDto> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct0)
    {
        using var cts = Budget(ct0);
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("shopper is required.");
        var user = await FindUserAsync(request.Shopper.Trim());
        return await BookClassCoreAsync(user, request.ClassId, request, forShopper: false, cts.Token);
    }

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct0)
    {
        using var cts = Budget(ct0);
        var ct = cts.Token;
        var user = await FindUserAsync(userName);
        if (!DateTimeOffset.TryParse(request.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var asked) ||
            !(request.StartTime!.Contains('Z') || request.StartTime.LastIndexOfAny(['+', '-']) > 9))
            throw StudioException.BadRequest("startTime must be an ISO-8601 date-time with a UTC offset.");

        var type = await FindAppointmentTypeAsync(request.SessionTypeId, ct);
        var zone = await _mb.GetSiteZoneAsync(ct);
        var startSite = TimeZoneInfo.ConvertTime(asked, zone);
        var wallStart = startSite.DateTime;
        if (startSite <= TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone))
            throw StudioException.BadRequest("startTime is in the past.");

        // The start must be one of the studio's session start times ...
        var times = await _mb.GetActiveSessionTimesAsync(request.SessionTypeId, ct);
        var grid = (times.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == request.SessionTypeId)
            ?.ActiveSessionTimes ?? times.ActiveSessionTimes ?? []).Select(ParseTimeOfDay).Where(t => t is not null).ToList();
        if (!grid.Contains(TimeOnly.FromDateTime(wallStart)))
            throw StudioException.BadRequest("startTime is not one of the session times offered for that session type.");

        // ... and a trainer must be bookable then.
        var avail = await _mb.GetBookableItemsAsync(request.SessionTypeId, DateOnly.FromDateTime(wallStart), request.StaffId,
            request.LocationId, type.ResourceRequired == true, ct);
        var match = avail.Items.FirstOrDefault(a => a.StartDateTime is { } s && a.Staff?.Id is not null && a.Location?.Id is not null &&
            s.DateTime <= wallStart && wallStart <= (a.BookableEndDateTime ?? a.EndDateTime ?? s).DateTime);
        if (match is null)
        {
            if (!avail.IsComplete)
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "Availability could not be read completely.");
            throw StudioException.Conflict("No trainer is available at that time.");
        }

        var client = await EnsureClientAsync(user, request, ct);
        var end = TimeZoneInfo.ConvertTime(new DateTimeOffset(wallStart, zone.GetUtcOffset(wallStart)).AddMinutes(type.DefaultTimeLength ?? 60), zone);
        var startIso = new DateTimeOffset(wallStart, zone.GetUtcOffset(wallStart));
        var key = $"{request.SessionTypeId}:{startIso.UtcDateTime:yyyyMMddTHHmm}";
        var proposed = new StudioBooking
        {
            Id = StudioBooking.IdFor(user.UserName!, StudioBooking.KindAppointment, key),
            UserKey = StudioBooking.KeyOf(user.UserName!), UserName = user.UserName!,
            Kind = StudioBooking.KindAppointment, TargetKey = key, MindbodyClientId = client.MindbodyClientId!,
            SessionTypeId = request.SessionTypeId, StaffId = match.Staff!.Id, LocationId = match.Location!.Id,
            StartTime = Iso(startIso), EndTime = Iso(end), StartUtc = startIso.UtcDateTime, Status = StudioBooking.StatusPending
        };
        var (row, owner) = await ClaimBookingAsync(proposed, VisitExistsAsync, ct);
        if (!owner) return ToDto(row);

        try
        {
            var response = await _mb.AddAppointmentAsync(new AddAppointmentRequest
            {
                ClientId = client.MindbodyClientId!,
                LocationId = match.Location!.Id!.Value,
                SessionTypeId = request.SessionTypeId,
                StaffId = match.Staff!.Id,
                // Mindbody takes the appointment start as the studio's wall-clock time and ignores the offset.
                StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(wallStart, DateTimeKind.Unspecified), TimeSpan.Zero),
                ResourceIds = type.ResourceRequired == true
                    ? match.ResourceAvailabilities?.Select(r => r.ResourceId).OfType<int>().Take(1).ToList() : null
            }, ct);
            row.AppointmentId = response.Appointment?.Id;
            await SaveAsync(row, StudioBooking.StatusActive, ct);
            _logger.LogInformation("Booked {User} into session type {Type} at {Start} as booking {Booking}",
                user.UserName, request.SessionTypeId, row.StartTime, row.Id);
            return ToDto(row);
        }
        catch (MindbodyUnknownOutcomeException)
        {
            await SettleCreateAsync(row, ct);
            return ToDto(row);
        }
        catch (StudioException)
        {
            await ReleaseBookingAsync(row);
            throw;
        }
    }

    // ----------------------------------------------------------- cancel

    public async Task<StudioBookingDto> CancelAsync(string userName, Guid bookingId, string kind, CancellationToken ct0)
    {
        using var cts = Budget(ct0);
        var ct = cts.Token;
        var key = StudioBooking.KeyOf(userName);
        var deadline = DateTime.UtcNow + ClaimWait;
        while (true)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == bookingId && b.UserKey == key && b.Kind == kind, ct)
                      ?? throw StudioException.NotFound("No such booking.");
            if (row.Status == StudioBooking.StatusCancelled) return ToDto(row); // already done: a repeated request succeeds

            var stale = DateTime.UtcNow - row.UpdatedUtc > StaleClaim;
            if (row.Status is StudioBooking.StatusPending or StudioBooking.StatusUnknown or StudioBooking.StatusCancelling)
            {
                if (!stale)
                {
                    Detach(row);
                    if (DateTime.UtcNow > deadline)
                        throw StudioException.Conflict("That booking is still being processed; try again shortly.");
                    await Task.Delay(250, ct);
                    continue;
                }
                // Settle by looking at what Mindbody holds.
                var exists = await VisitExistsAsync(row, ct);
                row.Status = exists ? StudioBooking.StatusActive : StudioBooking.StatusCancelled;
                row.Version++; row.UpdatedUtc = DateTime.UtcNow;
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { Detach(row); }
                continue;
            }

            // Active: take the cancel claim with a versioned write.
            if (row.StartUtc <= DateTime.UtcNow)
                throw StudioException.Conflict("That booking has already started and cannot be cancelled.");
            row.Status = StudioBooking.StatusCancelling; row.Version++; row.UpdatedUtc = DateTime.UtcNow;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                Detach(row); // another request is cancelling it; wait for its result
                continue;
            }

            try
            {
                if (row.Kind == StudioBooking.KindClass)
                {
                    await _mb.RemoveClientFromClassAsync(row.MindbodyClientId, row.ClassId!.Value, row.VisitId, ct);
                }
                else
                {
                    var appointmentId = row.AppointmentId;
                    if (appointmentId is null)
                    {
                        var v = await FindAppointmentVisitAsync(row.MindbodyClientId,
                            DateTimeOffset.Parse(row.StartTime, CultureInfo.InvariantCulture).DateTime, row.StaffId, null, ct);
                        appointmentId = v?.AppointmentId;
                    }
                    if (appointmentId is null) throw new StudioException(HttpStatusCode.BadGateway, "The appointment could not be found at the studio.");
                    await _mb.CancelAppointmentAsync(appointmentId.Value, ct);
                }
                await SaveAsync(row, StudioBooking.StatusCancelled, CancellationToken.None);
                _logger.LogInformation("Cancelled booking {Booking} for {User}", row.Id, row.UserName);
                return ToDto(row);
            }
            catch (MindbodyUnknownOutcomeException)
            {
                bool stillThere;
                try { stillThere = await VisitExistsAsync(row, ct); }
                catch (StudioException)
                {
                    // Unknown: leave 'cancelling'; the next request settles it once it is stale.
                    throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.");
                }
                if (!stillThere)
                {
                    await SaveAsync(row, StudioBooking.StatusCancelled, CancellationToken.None);
                    return ToDto(row);
                }
                await SaveAsync(row, StudioBooking.StatusActive, CancellationToken.None);
                throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.");
            }
            catch (StudioException)
            {
                await SaveAsync(row, StudioBooking.StatusActive, CancellationToken.None); // refused: still booked
                throw;
            }
        }
    }
}
