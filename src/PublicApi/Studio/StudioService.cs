using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

// ---- request / response shapes -----------------------------------------------------------------------

public record NewClientDetails
{
    public int? HomeLocationId { get; init; }
    public string? AddressLine1 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string? BirthDate { get; init; }
    public string? MobilePhone { get; init; }
    public string? ReferredBy { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Email { get; init; }
}

public record StudioClassDto(int Id, string? Name, string? Description, string? ImageUrl, int? LocationId, string? LocationName,
    string? TrainerName, string? TrainerImageUrl, string StartTime, string EndTime, int? Capacity, int? Booked, bool Bookable);

public record ClassListResult(IReadOnlyList<StudioClassDto> Classes, bool Truncated, int TotalResults);

public record SlotDto(string StartTime, string EndTime);

public record SlotListResult(int SessionTypeId, IReadOnlyList<SlotDto> Slots);

public record BookingResult(long BookingId, string Kind, string StartTime, string EndTime, bool AlreadyBooked, int? ClassId = null);

public record CancelResult(long BookingId, string Status, bool AlreadyCancelled);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? Active, bool? ClassTeacher, bool? AppointmentInstructor, string? ImageUrl, string? Bio);

public record TrainerListResult(IReadOnlyList<TrainerDto> Trainers, bool Truncated, int TotalResults);

/// <summary>The studio features. Every refusal is a <see cref="StudioException"/> carrying a 4xx status and a reason.</summary>
public class StudioService
{
    private const int MAX_RANGE_DAYS = 92;
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PendingTakeover = TimeSpan.FromSeconds(90);
    private const string CLASS = "class";
    private const string APPT = "appt";

    private readonly MindbodyGateway _gw;
    private readonly SiteContext _site;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, SiteContext site, CatalogContext db, ILogger<StudioService> logger)
    {
        _gw = gw;
        _site = site;
        _db = db;
        _logger = logger;
    }

    public static string NormalizeIdentity(string identity) => identity.Trim().ToUpperInvariant();

    // =====================================================================================================
    // 1. classes
    // =====================================================================================================

    public async Task<ClassListResult> ListClassesAsync(string identity, string? from, string? to, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var (start, end) = ResolveRange(from, to, zone, defaultDays: 7);

        var clientId = (await FindClientAsync(identity))?.MindbodyClientId;
        // Mindbody compares dates only, so fetch a day either side and cut to the exact range here.
        var page = await _gw.GetClassesAsync(StudioTime.ToWire(start.AddDays(-1)), StudioTime.ToWire(end.AddDays(1)), null, true, clientId, ct);
        var now = StudioTime.Now(zone);

        var list = new List<(DateTime Start, StudioClassDto Dto)>();
        foreach (var c in page.Items)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
            var s = StudioTime.Wall(c.StartDateTime.Value);
            var e = StudioTime.Wall(c.EndDateTime.Value);
            if (s.Date < start || s.Date > end) continue;
            if (e <= now) continue; // already over
            if (!IsBookableByShopper(c, clientId != null)) continue;
            list.Add((s, ToDto(c, s, e, zone, bookable: true)));
        }
        return new ClassListResult(list.OrderBy(x => x.Start).Select(x => x.Dto).ToList(), page.Truncated, page.Total);
    }

    private static bool IsBookableByShopper(Class c, bool clientKnown) =>
        c.Active == true && c.IsCanceled != true && (!clientKnown || c.IsAvailable != false);

    private static StudioClassDto ToDto(Class c, DateTime s, DateTime e, TimeZoneInfo zone, bool bookable) =>
        new(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description, c.ClassDescription?.ImageUrl,
            c.Location?.Id, c.Location?.Name,
            // shoppers see the trainer's display name and picture only, never contact details
            c.Staff is null ? null : (string.IsNullOrWhiteSpace(c.Staff.DisplayName) ? $"{c.Staff.FirstName} {c.Staff.LastName}".Trim() : c.Staff.DisplayName),
            c.Staff?.ImageUrl,
            StudioTime.Format(s, zone), StudioTime.Format(e, zone), c.MaxCapacity, c.TotalBooked, bookable);

    private (DateTime Start, DateTime End) ResolveRange(string? from, string? to, TimeZoneInfo zone, int defaultDays)
    {
        DateTime start, end;
        var today = StudioTime.Today(zone);
        if (string.IsNullOrWhiteSpace(from)) start = today;
        else if (!StudioTime.TryParseDate(from, out start)) throw new StudioException(400, "'from' must be a date such as 2026-12-05.");
        if (string.IsNullOrWhiteSpace(to)) end = string.IsNullOrWhiteSpace(from) ? today.AddDays(defaultDays) : start.AddDays(defaultDays);
        else if (!StudioTime.TryParseDate(to, out end)) throw new StudioException(400, "'to' must be a date such as 2026-12-12.");
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if ((end - start).TotalDays > MAX_RANGE_DAYS) throw new StudioException(400, $"The range may cover at most {MAX_RANGE_DAYS} days.");
        return (start.Date, end.Date);
    }

    // =====================================================================================================
    // 2. session times
    // =====================================================================================================

    public async Task<SlotListResult> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw new StudioException(400, "'from' and 'to' dates are required.");
        var zone = await _site.GetZoneAsync(ct);
        var (start, end) = ResolveRange(from, to, zone, 0);

        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength ?? throw new StudioException(422, "That session type has no set length, so its times cannot be listed.");

        // The times a session may start at on any day, whether or not a trainer is free.
        var resp = await _gw.GetActiveSessionTimesAsync(sessionTypeId.Value, ct);
        var times = resp.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? new List<string>();
        var parsed = new List<TimeSpan>();
        foreach (var t in times)
        {
            if (TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var ts)) parsed.Add(ts);
            else if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) parsed.Add(dt.TimeOfDay);
            else throw new StudioException(502, "The studio system returned session times that could not be read.");
        }
        parsed.Sort();

        var slots = new List<SlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
            foreach (var ts in parsed)
            {
                var s = day + ts;
                if (zone.IsInvalidTime(s)) continue; // does not exist on a spring-forward day
                slots.Add(new SlotDto(StudioTime.Format(s, zone), StudioTime.Format(s.AddMinutes(length), zone)));
            }
        return new SlotListResult(sessionTypeId.Value, slots);
    }

    private async Task<SessionType> RequireAppointmentTypeAsync(int id, CancellationToken ct)
    {
        var types = await _gw.GetSessionTypesAsync(ct);
        var type = types.Items.FirstOrDefault(t => t.Id == id);
        if (type is null || type.Type != Type1.Appointment)
            throw new StudioException(404, "That is not a one-to-one session type the studio offers.");
        return type;
    }

    // =====================================================================================================
    // studio clients
    // =====================================================================================================

    private Task<StudioClient?> FindClientAsync(string identity) =>
        _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Identity == NormalizeIdentity(identity) && c.Status == StudioClaimStatus.Done);

    private async Task<StudioClient> RequireClientAsync(string identity)
    {
        var c = await FindClientAsync(identity);
        if (c?.MindbodyClientId is null) throw new StudioException(404, "That shopper has no studio client yet.");
        return c;
    }

    /// <summary>The shopper's studio client, created once from the eShop identity on the first booking.</summary>
    private async Task<StudioClient> EnsureClientAsync(string identity, NewClientDetails? details, CancellationToken ct)
    {
        var key = NormalizeIdentity(identity);
        var done = await FindClientAsync(identity);
        if (done?.MindbodyClientId != null) return done;

        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Identity == key, ct);
        var email = ResolveEmail(identity, details);

        if (existing == null)
        {
            var ready = await ValidateNewClientAsync(identity, details, email, ct);
            var claim = new StudioClient { Identity = key };
            if (!await TryClaimAsync(claim))
                existing = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.Identity == key, ct);
            else
                return await CreateClientAsync(key, ready, ct);
        }

        // someone else holds (or held) the claim
        if (existing!.Status == StudioClaimStatus.Done && existing.MindbodyClientId != null) return existing;
        var settled = await WaitForClientAsync(key, ct);
        if (settled != null) return settled;

        // still pending: did the earlier attempt actually create the client?
        var found = await FindProviderClientAsync(email, details?.FirstName, details?.LastName, ct);
        if (found != null) return await MarkClientDoneAsync(key, found.Id!, found.UniqueId);
        if (DateTime.UtcNow - existing.CreatedUtc < PendingTakeover)
            throw new StudioException(409, "Your studio profile is being created; please try again in a moment.");

        var ready2 = await ValidateNewClientAsync(identity, details, email, ct);
        return await CreateClientAsync(key, ready2, ct);
    }

    private static string? ResolveEmail(string identity, NewClientDetails? d) =>
        identity.Contains('@') ? identity.Trim() : d?.Email?.Trim();

    private async Task<StudioClient?> WaitForClientAsync(string key, CancellationToken ct)
    {
        var until = DateTime.UtcNow + PendingWait;
        while (DateTime.UtcNow < until)
        {
            var c = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.Identity == key, ct);
            if (c == null) return null;
            if (c.Status == StudioClaimStatus.Done && c.MindbodyClientId != null) return c;
            await Task.Delay(400, ct);
        }
        return null;
    }

    private record ReadyClient(AddClientRequest Request, string? Email, string FirstName, string LastName);

    private async Task<ReadyClient> ValidateNewClientAsync(string identity, NewClientDetails? d, string? email, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        if (d is null) d = new NewClientDetails();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need("addressLine1", d.AddressLine1);
        Need("city", d.City);
        Need("state", d.State);
        Need("postalCode", d.PostalCode);
        Need("birthDate", d.BirthDate);
        Need("mobilePhone", d.MobilePhone);
        Need("referredBy", d.ReferredBy);
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@')) missing.Add("email");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details to register you with the studio: " + string.Join(", ", missing) + ".");

        if (!StudioTime.TryParseDate(d.BirthDate, out var birth) || birth > DateTime.UtcNow.Date || birth.Year < 1900)
            throw new StudioException(400, "'birthDate' must be a past date such as 1990-05-17.");

        var locations = await _gw.GetLocationsAsync(ct);
        if (locations.Truncated || !locations.Items.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(400, "'homeLocationId' is not one of the studio's locations.");

        var referrals = await _gw.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "'referredBy' must be one of: " + string.Join(", ", referrals) + ".");

        // anything else the studio demands of every new client that this request has not supplied
        var required = await _gw.GetRequiredClientFieldsAsync(ct);
        var supplied = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["AddressLine1"] = d.AddressLine1, ["City"] = d.City, ["State"] = d.State, ["PostalCode"] = d.PostalCode,
            ["BirthDate"] = d.BirthDate, ["MobilePhone"] = d.MobilePhone, ["ReferredBy"] = d.ReferredBy, ["Email"] = email,
            ["FirstName"] = "x", ["LastName"] = "x", ["HomeLocation"] = "x",
        };
        var unmet = required.Where(r => supplied.TryGetValue(r, out var v) ? string.IsNullOrWhiteSpace(v) : false).ToList();
        if (unmet.Count > 0)
            throw new StudioException(400, "The studio also requires: " + string.Join(", ", unmet) + ".");

        var local = email!.Split('@')[0];
        var domain = email.Split('@').Length > 1 ? email.Split('@')[1] : "shopper";
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? domain : d.LastName.Trim();

        var request = new AddClientRequest
        {
            FirstName = first,
            LastName = last,
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = StudioTime.ToNoonUtc(birth),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
        return new ReadyClient(request, email, first, last);
    }

    private async Task<StudioClient> CreateClientAsync(string key, ReadyClient ready, CancellationToken ct)
    {
        try
        {
            var resp = await _gw.AddClientAsync(ready.Request, ct);
            var id = resp.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new StudioException(502, "The studio system did not confirm the new client.", outcomeUnknown: true);
            return await MarkClientDoneAsync(key, id, resp.Client?.UniqueId);
        }
        catch (Exception ex) when (ex is StudioException { OutcomeUnknown: true } || ex is OperationCanceledException)
        {
            // the client may have been created: settle by looking it up (own deadline, caller's may be spent)
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            ClientWithSuspensionInfo? found = null;
            try { found = await FindProviderClientAsync(ready.Email, ready.FirstName, ready.LastName, cts.Token); } catch (StudioException) { }
            if (found != null) return await MarkClientDoneAsync(key, found.Id!, found.UniqueId);
            throw new StudioException(409, "Your studio profile is still being created; please try again in a moment.", inner: ex);
        }
        catch (StudioException ex)
        {
            // refused. If it exists already (a repeat of an earlier request) adopt it, otherwise release the claim.
            ClientWithSuspensionInfo? found = null;
            try { found = await FindProviderClientAsync(ready.Email, ready.FirstName, ready.LastName, ct); } catch (StudioException) { }
            if (found != null && ex.Status == 422) return await MarkClientDoneAsync(key, found.Id!, found.UniqueId);
            await ReleaseAsync(_db.StudioClients.Where(c => c.Identity == key && c.Status == StudioClaimStatus.Pending));
            throw;
        }
    }

    private async Task<ClientWithSuspensionInfo?> FindProviderClientAsync(string? email, string? first, string? last, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var hits = await _gw.FindClientsAsync(email, ct);
        return hits.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Id));
    }

    private async Task<StudioClient> MarkClientDoneAsync(string key, string mindbodyId, long? uniqueId)
    {
        var row = await _db.StudioClients.FirstAsync(c => c.Identity == key);
        row.MindbodyClientId = mindbodyId;
        row.MindbodyUniqueId = uniqueId;
        row.Status = StudioClaimStatus.Done;
        await _db.SaveChangesAsync();
        _db.Entry(row).State = EntityState.Detached;
        return row;
    }

    // =====================================================================================================
    // claims
    // =====================================================================================================

    /// <summary>Inserts the claim; false when the store refuses it because the key is already claimed.</summary>
    private async Task<bool> TryClaimAsync<T>(T entity) where T : class
    {
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync();
            _db.Entry(entity).State = EntityState.Detached;
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(entity).State = EntityState.Detached;
            // only a duplicate means "claimed already"; anything else is a real failure
            var exists = entity switch
            {
                StudioClient c => await _db.StudioClients.AsNoTracking().AnyAsync(x => x.Identity == c.Identity),
                StudioBooking b => await _db.StudioBookings.AsNoTracking().AnyAsync(x => x.Identity == b.Identity && x.Kind == b.Kind && x.Reference == b.Reference),
                StudioCancellation k => await _db.StudioCancellations.AsNoTracking().AnyAsync(x => x.Identity == k.Identity && x.Kind == k.Kind && x.BookingId == k.BookingId),
                _ => false,
            };
            if (exists) return false;
            throw;
        }
    }

    private async Task ReleaseAsync<T>(IQueryable<T> rows) where T : class
    {
        _db.RemoveRange(await rows.ToListAsync());
        await _db.SaveChangesAsync();
    }

    // =====================================================================================================
    // 3. book
    // =====================================================================================================

    public async Task<BookingResult> BookClassAsync(string identity, int? classId, NewClientDetails? details, CancellationToken ct)
    {
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        var client = await EnsureClientAsync(identity, details, ct);
        return await PlaceClassAsync(NormalizeIdentity(identity), client, classId.Value, admin: false, ct);
    }

    /// <summary>A front-desk operator places a shopper in any class of the timetable.</summary>
    public async Task<BookingResult> BookClassForShopperAsync(string? shopper, int? classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.");
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        var client = await RequireClientAsync(shopper);
        return await PlaceClassAsync(NormalizeIdentity(shopper), client, classId.Value, admin: true, ct);
    }

    private async Task<BookingResult> PlaceClassAsync(string key, StudioClient client, int classId, bool admin, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        // read the class from the timetable (nothing hidden); the viewer id makes IsAvailable reflect this client
        // without dates Mindbody searches only today, so look across the whole timetable year
        var today = StudioTime.Today(zone);
        var page = await _gw.GetClassesAsync(StudioTime.ToWire(today.AddDays(-1)), StudioTime.ToWire(today.AddDays(366)),
            new[] { classId }, false, admin ? null : client.MindbodyClientId, ct);
        var cls = page.Items.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null || cls.EndDateTime is null) throw new StudioException(404, "There is no such class in the studio's timetable.");
        var s = StudioTime.Wall(cls.StartDateTime.Value);
        var e = StudioTime.Wall(cls.EndDateTime.Value);
        string start = StudioTime.Format(s, zone), end = StudioTime.Format(e, zone);

        void Validate()
        {
            if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
            if (!admin && cls.Active != true) throw new StudioException(409, "That class is not open for booking.");
            if (!admin && cls.IsAvailable == false) throw new StudioException(409, "That class is not available to you.");
            if (e <= StudioTime.Now(zone)) throw new StudioException(409, "That class has already finished.");
            if (cls.MaxCapacity.HasValue && (cls.TotalBooked ?? 0) >= cls.MaxCapacity.Value)
                throw new StudioException(409, "That class is full.");
        }

        var visit = await PlaceAsync(key, CLASS, classId.ToString(CultureInfo.InvariantCulture), Validate,
            async token =>
            {
                var r = await _gw.AddClientToClassAsync(client.MindbodyClientId!, classId, token);
                return r.Visit?.Id ?? throw new StudioException(502, "The studio system did not confirm the booking.", outcomeUnknown: true);
            },
            async token =>
            {
                var sched = await ScheduleAsync(client, zone, token);
                return sched.FirstOrDefault(v => v.ClassId == classId && v.Id != null && v.LateCancelled != true)?.Id;
            }, ct);
        return new BookingResult(visit.Id, "class", start, end, visit.Replay, classId);
    }

    public async Task<BookingResult> BookAppointmentAsync(string identity, int? sessionTypeId, string? startTime, int? locationId,
        long? staffId, NewClientDetails? details, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        var zone = await _site.GetZoneAsync(ct);
        if (!StudioTime.TryParseToStudioWall(startTime, zone, out var wall))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time such as 2026-12-07T09:00:00-08:00.");
        var client = await EnsureClientAsync(identity, details, ct);
        var key = NormalizeIdentity(identity);

        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength ?? throw new StudioException(422, "That session type has no set length, so it cannot be booked.");

        // the start must be one the studio offers: a bookable opening for this session type
        var open = await _gw.GetBookableItemsAsync(sessionTypeId.Value, locationId,
            StudioTime.ToInstant(wall.Date, zone), StudioTime.ToInstant(wall.Date.AddDays(1).AddSeconds(-1), zone), ct);
        if (open.Truncated) throw new StudioException(502, "The studio's availability could not be fully read; please try again.");
        var slot = open.Items.FirstOrDefault(a =>
            a.StartDateTime != null && a.Staff?.Id != null && a.Location?.Id != null
            && StudioTime.Wall(a.StartDateTime.Value) <= wall
            && wall <= (a.BookableEndDateTime != null ? StudioTime.Wall(a.BookableEndDateTime.Value)
                        : (a.EndDateTime != null ? StudioTime.Wall(a.EndDateTime.Value).AddMinutes(-length) : StudioTime.Wall(a.StartDateTime.Value)))
            && (staffId == null || a.Staff.Id == staffId)
            && (locationId == null || a.Location.Id == locationId));
        string reference = $"{locationId?.ToString(CultureInfo.InvariantCulture) ?? slot?.Location?.Id?.ToString(CultureInfo.InvariantCulture) ?? "-"}|{sessionTypeId}|{wall.Ticks}";

        var wallEnd = wall.AddMinutes(length);
        string start = StudioTime.Format(wall, zone), end = StudioTime.Format(wallEnd, zone);

        void Validate()
        {
            if (slot is null) throw new StudioException(409, "That time is not available for that session.");
            if (wall <= StudioTime.Now(zone)) throw new StudioException(409, "That time has already passed.");
        }

        var visit = await PlaceAsync(key, APPT, reference, Validate,
            async token =>
            {
                var r = await _gw.AddAppointmentAsync(new AddAppointmentRequest
                {
                    ClientId = client.MindbodyClientId!,
                    LocationId = slot!.Location!.Id!.Value,
                    SessionTypeId = sessionTypeId,
                    StaffId = slot.Staff!.Id,
                    StartDateTime = StudioTime.ToWire(wall),
                    EndDateTime = StudioTime.ToWire(wallEnd),
                    ApplyPayment = false,
                    SendEmail = false,
                }, token);
                return r.Appointment?.Id ?? throw new StudioException(502, "The studio system did not confirm the booking.", outcomeUnknown: true);
            },
            async token =>
            {
                // the client schedule lists classes only; one-to-one sessions are read from the appointments list
                var appts = await AppointmentsAsync(client, zone, token);
                return appts.FirstOrDefault(a => a.Id != null && a.StartDateTime != null && StudioTime.Wall(a.StartDateTime.Value) == wall
                                                 && a.SessionTypeId == sessionTypeId && !IsCancelled(a))?.Id;
            }, ct);
        return new BookingResult(visit.Id, "appointment", start, end, visit.Replay);
    }

    private record Placed(long Id, bool Replay);

    /// <summary>
    /// claim -> Mindbody call -> record. The claim (a row keyed by shopper+target) is written before anything
    /// reaches Mindbody, so a second request for the same booking is stopped here, not at the provider.
    /// </summary>
    private async Task<Placed> PlaceAsync(string key, string kind, string reference, Action validate,
        Func<CancellationToken, Task<long>> send, Func<CancellationToken, Task<long?>> findInProvider, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            var row = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.Identity == key && b.Kind == kind && b.Reference == reference, ct);
            if (row is { Status: StudioClaimStatus.Done, BookingId: not null }) return new Placed(row.BookingId.Value, true);

            validate();

            if (row == null)
            {
                if (!await TryClaimAsync(new StudioBooking { Identity = key, Kind = kind, Reference = reference }))
                    continue; // lost the race: the winner's row decides on the next round
                return await SendAndRecordAsync(key, kind, reference, send, findInProvider, ct);
            }

            // pending: another request (or an earlier attempt that never finished) holds the claim
            var settled = await WaitForBookingAsync(key, kind, reference, ct);
            if (settled != null) return new Placed(settled.Value, true);
            var found = await findInProvider(ct);
            if (found != null)
            {
                await RecordBookingAsync(key, kind, reference, found.Value);
                return new Placed(found.Value, true);
            }
            if (DateTime.UtcNow - row.CreatedUtc < PendingTakeover)
                throw new StudioException(409, "That booking is already being processed; please check again in a moment.");
            // a stale claim from an attempt that never reached the provider: take it over
            var stale = await _db.StudioBookings.FirstAsync(b => b.Identity == key && b.Kind == kind && b.Reference == reference, ct);
            stale.CreatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            _db.Entry(stale).State = EntityState.Detached;
            return await SendAndRecordAsync(key, kind, reference, send, findInProvider, ct);
        }
        throw new StudioException(409, "That booking is already being processed; please check again in a moment.");
    }

    private async Task<Placed> SendAndRecordAsync(string key, string kind, string reference,
        Func<CancellationToken, Task<long>> send, Func<CancellationToken, Task<long?>> findInProvider, CancellationToken ct)
    {
        try
        {
            var id = await send(ct);
            await RecordBookingAsync(key, kind, reference, id);
            return new Placed(id, false);
        }
        catch (Exception ex) when (ex is StudioException { OutcomeUnknown: true } || ex is OperationCanceledException)
        {
            // the write may have landed: settle by reading Mindbody under a deadline of its own
            _logger.LogWarning("Booking outcome unknown for {Kind}; reading the schedule to settle it", kind);
            long? found = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                found = await findInProvider(cts.Token);
            }
            catch (StudioException) { }
            catch (OperationCanceledException) { }
            if (found != null)
            {
                await RecordBookingAsync(key, kind, reference, found.Value);
                return new Placed(found.Value, false);
            }
            // claim stays pending: the app's retry meets it and re-reads before anything is sent again
            throw new StudioException(409, "The booking is being confirmed; please check again in a moment.", inner: ex);
        }
        catch (StudioException)
        {
            // refused: nothing was booked, so free the claim
            await ReleaseAsync(_db.StudioBookings.Where(b => b.Identity == key && b.Kind == kind && b.Reference == reference));
            throw;
        }
    }

    private async Task RecordBookingAsync(string key, string kind, string reference, long bookingId)
    {
        var row = await _db.StudioBookings.FirstAsync(b => b.Identity == key && b.Kind == kind && b.Reference == reference);
        row.BookingId = bookingId;
        row.Status = StudioClaimStatus.Done;
        await _db.SaveChangesAsync();
        _db.Entry(row).State = EntityState.Detached;
    }

    private async Task<long?> WaitForBookingAsync(string key, string kind, string reference, CancellationToken ct)
    {
        var until = DateTime.UtcNow + PendingWait;
        while (DateTime.UtcNow < until)
        {
            var r = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Identity == key && b.Kind == kind && b.Reference == reference, ct);
            if (r == null) return null;
            if (r.Status == StudioClaimStatus.Done && r.BookingId != null) return r.BookingId;
            await Task.Delay(400, ct);
        }
        return null;
    }

    private async Task<IReadOnlyList<Appointment>> AppointmentsAsync(StudioClient client, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioTime.Today(zone);
        var page = await _gw.GetClientAppointmentsAsync(client.MindbodyClientId!, StudioTime.ToWire(today.AddDays(-1)), StudioTime.ToWire(today.AddDays(366)), ct);
        return page.Items;
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status?.Value is { } s && s.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    private async Task<IReadOnlyList<VisitWithWaitlistInfo>> ScheduleAsync(StudioClient client, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioTime.Today(zone);
        var page = await _gw.GetClientScheduleAsync(client.MindbodyClientId!, StudioTime.ToWire(today.AddDays(-1)), StudioTime.ToWire(today.AddDays(366)), ct);
        return page.Items;
    }

    // =====================================================================================================
    // 4. cancel
    // =====================================================================================================

    public Task<CancelResult> CancelClassBookingAsync(string identity, long bookingId, CancellationToken ct) =>
        CancelAsync(identity, CLASS, bookingId, ct);

    public Task<CancelResult> CancelAppointmentBookingAsync(string identity, long bookingId, CancellationToken ct) =>
        CancelAsync(identity, APPT, bookingId, ct);

    private async Task<CancelResult> CancelAsync(string identity, string kind, long bookingId, CancellationToken ct)
    {
        var key = NormalizeIdentity(identity);
        var client = await FindClientAsync(identity);
        // a shopper can only ever reach a booking through their own client; unknown ids look like "not found"
        if (client?.MindbodyClientId is null) throw new StudioException(404, "You have no such booking.");

        // repeating a cancel that already happened is a success, not a failure
        var done = await _db.StudioCancellations.AsNoTracking()
            .AnyAsync(c => c.Identity == key && c.Kind == kind && c.BookingId == bookingId && c.Status == StudioClaimStatus.Done, ct);
        if (done) return new CancelResult(bookingId, "cancelled", true);

        var zone = await _site.GetZoneAsync(ct);
        var (owned, _, classId) = await LookUpBookingAsync(client, zone, kind, bookingId, ct);
        var local = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Identity == key && b.Kind == kind && b.BookingId == bookingId, ct);
        // ownership: the booking must be on this shopper's own client at Mindbody, or one this app placed for them
        if (!owned && local is null) throw new StudioException(404, "You have no such booking.");

        if (!await TryClaimAsync(new StudioCancellation { Identity = key, Kind = kind, BookingId = bookingId }))
        {
            var row = await _db.StudioCancellations.AsNoTracking().FirstAsync(c => c.Identity == key && c.Kind == kind && c.BookingId == bookingId, ct);
            if (row.Status == StudioClaimStatus.Done) return new CancelResult(bookingId, "cancelled", true);
            // pending: is it gone at the provider already?
            if (!(await LookUpBookingAsync(client, zone, kind, bookingId, ct)).Active) return await FinishCancelAsync(key, kind, bookingId);
            if (DateTime.UtcNow - row.CreatedUtc < PendingTakeover)
                throw new StudioException(409, "That cancellation is already being processed; please check again in a moment.");
            // stale claim from an attempt that never reached the provider: carry on and send it
        }

        try
        {
            if (kind == CLASS)
            {
                var cid = classId ?? int.Parse(local!.Reference, CultureInfo.InvariantCulture);
                int? visitId = bookingId is >= int.MinValue and <= int.MaxValue ? (int)bookingId : null;
                await _gw.RemoveClientFromClassAsync(client.MindbodyClientId, cid, visitId, ct);
            }
            else
            {
                await _gw.CancelAppointmentAsync(bookingId, ct);
            }
        }
        catch (Exception ex) when (ex is StudioException { OutcomeUnknown: true } || ex is OperationCanceledException)
        {
            // the cancel may have landed (the provider can answer 200 with a body the SDK cannot read): settle by reading
            bool gone = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                gone = !(await LookUpBookingAsync(client, zone, kind, bookingId, cts.Token)).Active;
            }
            catch (StudioException) { }
            catch (OperationCanceledException) { }
            if (!gone) throw new StudioException(409, "The cancellation is being confirmed; please check again in a moment.", inner: ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(_db.StudioCancellations.Where(c => c.Identity == key && c.Kind == kind && c.BookingId == bookingId));
            throw;
        }
        return await FinishCancelAsync(key, kind, bookingId);
    }

    /// <summary>Is this booking on the client at Mindbody, and still live? Class visits come from the client schedule, sessions from the appointments list.</summary>
    private async Task<(bool Owned, bool Active, int? ClassId)> LookUpBookingAsync(StudioClient client, TimeZoneInfo zone, string kind, long bookingId, CancellationToken ct)
    {
        if (kind == CLASS)
        {
            var v = (await ScheduleAsync(client, zone, ct)).FirstOrDefault(x => x.Id == bookingId && x.ClassId > 0);
            if (v is null) return (false, false, null);
            if (v.ClientId != null && !string.Equals(v.ClientId, client.MindbodyClientId, StringComparison.Ordinal)) return (false, false, null);
            var status = v.AppointmentStatus?.Value;
            var active = v.LateCancelled != true && !(status != null && status.Contains("cancel", StringComparison.OrdinalIgnoreCase));
            return (true, active, v.ClassId);
        }
        var a = (await AppointmentsAsync(client, zone, ct)).FirstOrDefault(x => x.Id == bookingId);
        return a is null ? (false, false, null) : (true, !IsCancelled(a), null);
    }

    private async Task<CancelResult> FinishCancelAsync(string key, string kind, long bookingId)
    {
        var c = await _db.StudioCancellations.FirstAsync(x => x.Identity == key && x.Kind == kind && x.BookingId == bookingId);
        c.Status = StudioClaimStatus.Done;
        // the place is free again, so the shopper can book it once more
        var bookings = await _db.StudioBookings.Where(b => b.Identity == key && b.Kind == kind && b.BookingId == bookingId).ToListAsync();
        _db.StudioBookings.RemoveRange(bookings);
        await _db.SaveChangesAsync();
        _db.Entry(c).State = EntityState.Detached;
        return new CancelResult(bookingId, "cancelled", false);
    }

    // =====================================================================================================
    // 5. trainers (front desk)
    // =====================================================================================================

    public async Task<TrainerListResult> ListTrainersAsync(CancellationToken ct)
    {
        var page = await _gw.GetStaffAsync(ct);
        var trainers = page.Items.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName,
            string.IsNullOrWhiteSpace(s.DisplayName) ? $"{s.FirstName} {s.LastName}".Trim() : s.DisplayName,
            s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
            s.Active, s.ClassTeacher, s.AppointmentInstructor, s.ImageUrl, s.Bio)).ToList();
        return new TrainerListResult(trainers, page.Truncated, page.Total);
    }
}
