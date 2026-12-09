using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Mb = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio bookings: validation against what the studio offers, claims, Mindbody calls, reconciliation.</summary>
public class StudioService
{
    private const int MaxRangeDays = 31;
    private const int MaxSlots = 2000;
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(30);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _mb;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, MindbodyGateway mb, TimeProvider time, ILogger<StudioService> logger)
    {
        _db = db;
        _mb = mb;
        _time = time;
        _logger = logger;
    }

    // ================================================================ time helpers

    private DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);

    private static DateTimeOffset SiteMidnight(TimeZoneInfo zone, DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static DateTimeOffset InSite(DateTimeOffset value, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(value, zone);

    /// <summary>
    /// Mindbody sends class and availability times as site-local wall-clock values with no UTC offset, which the SDK parses
    /// with the host's own offset. A value carrying the host's offset is therefore read as the site's wall clock (so the result
    /// does not depend on the host's time zone); a value with any other offset is a real instant and is converted.
    /// </summary>
    private static DateTimeOffset ToSite(DateTimeOffset value, TimeZoneInfo zone)
    {
        var hostOffset = TimeZoneInfo.Local.GetUtcOffset(value.DateTime);
        if (value.Offset != hostOffset) return TimeZoneInfo.ConvertTime(value, zone);
        var wall = DateTime.SpecifyKind(value.DateTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTimeOffset InSite(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);

    private (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to, TimeZoneInfo zone)
    {
        var start = from ?? Today(zone);
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");
        return (start, end);
    }

    // ================================================================ 1. classes

    public async Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.SiteZoneAsync(ct);
        var (start, end) = Range(from, to, zone);
        var now = _time.GetUtcNow();
        var result = await _mb.ClassesAsync(SiteMidnight(zone, start), SiteMidnight(zone, end.AddDays(1)).AddSeconds(-1), null, true, ct);

        var classes = result.Items
            .Where(c => c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null)
            .Where(c => c.Active != false && c.IsCanceled != true && c.IsAvailable != false)
            .Select(c => (Class: c, Start: ToSite(c.StartDateTime!.Value, zone), End: ToSite(c.EndDateTime!.Value, zone)))
            .Where(c => c.End > now)
            .Where(c => DateOnly.FromDateTime(c.Start.DateTime) >= start && DateOnly.FromDateTime(c.Start.DateTime) <= end)
            .OrderBy(c => c.Start)
            .Select(c => new ClassDto(c.Class.Id!.Value, c.Class.ClassDescription?.Name, c.Start, c.End, c.Class.Location?.Id,
                c.Class.Location?.Name, c.Class.Staff?.DisplayName,
                c.Class.MaxCapacity is null ? null : Math.Max(0, c.Class.MaxCapacity.Value - (c.Class.TotalBooked ?? 0))))
            .ToList();
        return new ClassListResponse(classes, result.Truncated, result.Total);
    }

    // ================================================================ 2. session times

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        var zone = await _mb.SiteZoneAsync(ct);
        var (start, end) = Range(from, to, zone);
        var sessionType = await RequireSessionTypeAsync(sessionTypeId.Value, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        var times = await SessionStartTimesAsync(sessionTypeId.Value, ct);

        var slots = new List<SlotDto>();
        var truncated = false;
        for (var day = start; day <= end && !truncated; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var local = day.ToDateTime(time, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(local)) continue; // nonexistent local time (DST gap)
                if (slots.Count >= MaxSlots) { truncated = true; break; }
                var startTime = new DateTimeOffset(local, zone.GetUtcOffset(local));
                slots.Add(new SlotDto(startTime, startTime + length));
            }
        }
        return new SlotListResponse(sessionTypeId.Value, slots, truncated);
    }

    private async Task<Mb.SessionType> RequireSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await _mb.SessionTypesAsync(ct);
        // One-to-one sessions only: class-type session types are booked through the class timetable.
        return types.FirstOrDefault(t => t.Id == id && t.Type?.Is("Appointment") == true)
               ?? throw new StudioException(404, "Unknown session type.");
    }

    /// <summary>The studio's start-time grid (time of day, site local) for a session type, whether or not a trainer is free.</summary>
    private async Task<List<TimeOnly>> SessionStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _mb.ActiveSessionTimesAsync(sessionTypeId, ct);
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var text in raw)
        {
            if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
        }
        return times.ToList();
    }

    // ================================================================ 5. trainers

    public async Task<TrainerListResponse> TrainersAsync(CancellationToken ct)
    {
        var result = await _mb.StaffAsync(ct);
        var trainers = result.Items.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email,
            s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active)).ToList();
        return new TrainerListResponse(trainers, result.Truncated, result.Total);
    }

    // ================================================================ ids

    private static string Hash(string text, int bytes) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, bytes).ToLowerInvariant();

    public static string ShopperKey(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName)) throw new StudioException(401, "Sign in to use studio bookings.");
        return userName.Trim().ToLowerInvariant();
    }

    private static string NewClientId(string shopperKey) => "ES" + Hash("client|" + shopperKey, 6);

    // ================================================================ client (created once per shopper)

    private async Task<StudioClient> EnsureClientAsync(string shopperKey, string? userName, ClientDetails? details, CancellationToken ct)
    {
        var client = await _db.StudioClients.FirstOrDefaultAsync(c => c.ShopperKey == shopperKey, ct);
        if (client?.State == StudioStates.Ready) return client;

        if (client is null)
        {
            if (details is null) throw new StudioException(409, "This shopper has no studio client yet.");
            await ValidateDetailsAsync(details, ct);
            client = new StudioClient
            {
                ShopperKey = shopperKey,
                NewId = NewClientId(shopperKey),
                HomeLocationId = details.HomeLocationId!.Value,
                State = StudioStates.Creating,
                CreatedUtc = _time.GetUtcNow().UtcDateTime,
            };
            _db.StudioClients.Add(client);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsClaimRefusal(ex))
            {
                // Another request claimed this shopper first: continue with its row.
                _db.Entry(client).State = EntityState.Detached;
                client = await _db.StudioClients.FirstAsync(c => c.ShopperKey == shopperKey, ct);
                if (client.State == StudioStates.Ready) return client;
            }
        }

        // Creating: the client may already exist in Mindbody (an earlier request lost its answer).
        if (await _mb.ClientExistsAsync(client.NewId, ct))
        {
            return await MarkClientReadyAsync(client, client.NewId, ct);
        }
        if (details is null) throw new StudioException(409, "The studio client for this shopper is still being created; send the first-booking details again.");
        await ValidateDetailsAsync(details, ct);

        try
        {
            var response = await _mb.AddClientAsync(new Mb.AddClientRequest
            {
                FirstName = NameOf(details.FirstName, userName, first: true),
                LastName = NameOf(details.LastName, userName, first: false),
                AddressLine1 = details.Street!.Trim(),
                City = details.City!.Trim(),
                State = details.State!.Trim(),
                PostalCode = details.PostalCode!.Trim(),
                BirthDate = new DateTimeOffset(details.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                MobilePhone = details.MobilePhone!.Trim(),
                ReferredBy = await MatchReferralAsync(details.HowHeard!, ct),
                HomeLocation = new Mb.Location { Id = details.HomeLocationId },
                Email = userName is not null && userName.Contains('@') ? userName.Trim() : null,
                NewId = client.NewId,
                SendAccountEmails = false,
                SendPromotionalEmails = false,
                SendScheduleEmails = false,
            }, ct);
            if (response.Status is not null && !response.Status.Equals("Success", StringComparison.OrdinalIgnoreCase))
                _logger.LogWarning("Studio client creation answered {Status}", response.Status);
            return await MarkClientReadyAsync(client, response.Client?.Id ?? client.NewId, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            // The write may have landed: settle by looking the client up under the id we chose.
            if (await TrySettleAsync(() => _mb.ClientExistsAsync(client.NewId, ct)))
                return await MarkClientReadyAsync(client, client.NewId, ct);
            throw;
        }
        catch (StudioException)
        {
            // Refused: release the claim so the shopper can try again with corrected details.
            _db.StudioClients.Remove(client);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>The studio needs a first and last name; the eShop identity only has a user name, so it is split into words
    /// unless the shopper supplied names. A single word serves as the first name and the last name is "Shopper".</summary>
    private static string NameOf(string? given, string? userName, bool first)
    {
        if (!string.IsNullOrWhiteSpace(given)) return given.Trim();
        var local = (userName ?? "shopper").Split('@')[0];
        var words = local.Split(['.', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) words = ["shopper"];
        static string Title(string w) => char.ToUpperInvariant(w[0]) + w[1..];
        if (first) return Title(words[0]);
        return words.Length > 1 ? string.Join(' ', words.Skip(1).Select(Title)) : "Shopper";
    }

    private async Task<StudioClient> MarkClientReadyAsync(StudioClient client, string mindbodyId, CancellationToken ct)
    {
        client.MindbodyClientId = mindbodyId;
        client.State = StudioStates.Ready;
        await _db.SaveChangesAsync(ct);
        return client;
    }

    private static async Task<bool> TrySettleAsync(Func<Task<bool>> lookup)
    {
        try { return await lookup(); }
        catch (StudioException) { return false; }
    }

    private async Task ValidateDetailsAsync(ClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need(d.Street, "street");
        Need(d.City, "city");
        Need(d.State, "state");
        Need(d.PostalCode, "postalCode");
        Need(d.MobilePhone, "mobilePhone");
        Need(d.HowHeard, "howHeard");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(400, "A first booking needs these details: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "'dateOfBirth' must be in the past.");

        var locations = await _mb.LocationsAsync(ct);
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw new StudioException(400, "'homeLocationId' is not one of the studio's locations.");
        await MatchReferralAsync(d.HowHeard!, ct);
    }

    private async Task<string> MatchReferralAsync(string howHeard, CancellationToken ct)
    {
        var types = await _mb.ReferralTypesAsync(ct);
        var match = types.FirstOrDefault(t => string.Equals(t, howHeard.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new StudioException(400, "'howHeard' must be one of: " + string.Join(", ", types) + ".");
    }

    // ================================================================ 3. book a class

    public Task<BookingResponse> BookClassAsync(string? userName, BookClassRequest request, CancellationToken ct) =>
        BookClassCoreAsync(ShopperKey(userName), userName, request.ClassId, request, adminRoute: false, ct);

    public async Task<BookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' is required.");
        return await BookClassCoreAsync(ShopperKey(request.Shopper), request.Shopper, request.ClassId, null, adminRoute: true, ct);
    }

    private async Task<BookingResponse> BookClassCoreAsync(string shopperKey, string? userName, int? classId, ClientDetails? details,
        bool adminRoute, CancellationToken ct)
    {
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        var zone = await _mb.SiteZoneAsync(ct);
        var bookingId = Hash($"class|{shopperKey}|{classId}", 16);

        // A repeat of a request that already succeeded is a success, not an error.
        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (existing?.State == StudioStates.Confirmed) return ToResponse(existing, zone);

        // The class must be one this application lists (shoppers: bookable ones; staff: any in the timetable).
        var today = Today(zone);
        var found = await _mb.ClassesAsync(SiteMidnight(zone, today.AddDays(-1)), SiteMidnight(zone, today.AddDays(120)),
            [classId.Value], schedulingWindow: !adminRoute, ct);
        var cls = found.Items.FirstOrDefault(c => c.Id == classId)
                  ?? throw new StudioException(404, "That class is not available for booking.");
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        if (!adminRoute && (cls.Active == false || cls.IsAvailable == false))
            throw new StudioException(404, "That class is not available for booking.");
        if (cls.StartDateTime is null || cls.EndDateTime is null) throw new StudioException(502, "The studio returned an incomplete class.");
        var classStart = ToSite(cls.StartDateTime.Value, zone);
        var classEnd = ToSite(cls.EndDateTime.Value, zone);
        if (classEnd <= _time.GetUtcNow()) throw new StudioException(409, "That class has already ended.");

        var client = await EnsureClientAsync(shopperKey, userName, details, ct);

        var candidate = new StudioBooking
        {
            Id = bookingId, ShopperKey = shopperKey, Kind = ClassKind, State = StudioStates.Pending, ClassId = classId,
            LocationId = cls.Location?.Id,
            StartUtc = classStart.UtcDateTime, EndUtc = classEnd.UtcDateTime,
        };
        var (row, done) = await ClaimOrSettleAsync(candidate, client, ct);
        if (done is not null) return ToResponse(done, zone);
        row = row!;

        // Full class: capacity check happens after the claim lookup so a repeat never fails on its own seat.
        if (cls.MaxCapacity is not null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity)
        {
            await ReleaseAsync(row);
            throw new StudioException(409, "That class is full.");
        }

        try
        {
            var response = await _mb.AddClientToClassAsync(client.MindbodyClientId!, classId.Value, ct);
            if (response.Visit?.WaitlistEntryId is not null)
            {
                await ReleaseAsync(row);
                throw new StudioException(409, "That class is full.");
            }
            row.VisitId = response.Visit?.Id;
            return await ConfirmAsync(row, zone, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            var visit = await FindVisitAsync(row, client, ct);
            if (visit is not null)
            {
                row.VisitId = visit.Id;
                return await ConfirmAsync(row, zone, ct);
            }
            await MarkUnknownAsync(row);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<Mb.Visit?> FindVisitAsync(StudioBooking row, StudioClient client, CancellationToken ct)
    {
        try
        {
            var visits = await _mb.ClassVisitsAsync(row.ClassId!.Value, ct);
            return visits.FirstOrDefault(v => string.Equals(v.ClientId, client.MindbodyClientId, StringComparison.OrdinalIgnoreCase)
                                              && v.LateCancelled != true);
        }
        catch (StudioException)
        {
            return null;
        }
    }

    // ================================================================ 3. book an appointment

    public async Task<BookingResponse> BookAppointmentAsync(string? userName, BookAppointmentRequest request, CancellationToken ct)
    {
        var shopperKey = ShopperKey(userName);
        if (request.SessionTypeId is null || request.LocationId is null || request.StaffId is null || request.StartTime is null)
            throw new StudioException(400, "'sessionTypeId', 'locationId', 'staffId' and 'startTime' are required.");
        var zone = await _mb.SiteZoneAsync(ct);
        var start = request.StartTime.Value;
        var bookingId = Hash($"appt|{shopperKey}|{request.SessionTypeId}|{request.StaffId}|{request.LocationId}|{start.UtcDateTime:O}", 16);

        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (existing?.State == StudioStates.Confirmed) return ToResponse(existing, zone);

        if (start <= _time.GetUtcNow()) throw new StudioException(400, "'startTime' must be in the future.");
        var sessionType = await RequireSessionTypeAsync(request.SessionTypeId.Value, ct);
        var locations = await _mb.LocationsAsync(ct);
        if (locations.All(l => l.Id != request.LocationId)) throw new StudioException(404, "Unknown location.");

        // The start must be a time the studio's grid offers for this session type ...
        var localStart = InSite(start, zone);
        var grid = await SessionStartTimesAsync(request.SessionTypeId.Value, ct);
        if (grid.Count > 0 && !grid.Contains(TimeOnly.FromDateTime(localStart.DateTime)))
            throw new StudioException(409, "That is not a start time the studio offers for this session.");
        // ... and a trainer must actually be free then, at that location.
        var day = DateOnly.FromDateTime(localStart.DateTime);
        var items = await _mb.BookableItemsAsync(request.SessionTypeId.Value, request.LocationId.Value, request.StaffId.Value,
            SiteMidnight(zone, day), SiteMidnight(zone, day.AddDays(1)).AddSeconds(-1), ct);
        var free = items.Items.Any(a => a.Staff?.Id == request.StaffId && a.Location?.Id == request.LocationId
                                        && a.StartDateTime is not null
                                        && ToSite(a.StartDateTime.Value, zone) <= start
                                        && start <= ToSite(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, zone));
        if (!free)
            throw new StudioException(items.Truncated ? 409 : 409, items.Truncated
                ? "Availability could not be confirmed for that time."
                : "That trainer is not free at that time.");

        var client = await EnsureClientAsync(shopperKey, userName, request, ct);

        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        var candidate = new StudioBooking
        {
            Id = bookingId, ShopperKey = shopperKey, Kind = AppointmentKind, State = StudioStates.Pending,
            SessionTypeId = request.SessionTypeId, LocationId = request.LocationId, StaffId = request.StaffId,
            StartUtc = start.UtcDateTime, EndUtc = (start + length).UtcDateTime,
        };
        var (row, done) = await ClaimOrSettleAsync(candidate, client, ct);
        if (done is not null) return ToResponse(done, zone);
        row = row!;

        try
        {
            var response = await _mb.AddAppointmentAsync(new Mb.AddAppointmentRequest
            {
                ClientId = client.MindbodyClientId!,
                LocationId = request.LocationId.Value,
                SessionTypeId = request.SessionTypeId,
                StaffId = request.StaffId,
                StartDateTime = localStart,
                PartnerExternalId = bookingId,
                SendEmail = false,
            }, ct);
            row.AppointmentId = response.Appointment?.Id;
            if (response.Appointment?.EndDateTime is { } end) row.EndUtc = ToSite(end, zone).UtcDateTime;
            return await ConfirmAsync(row, zone, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            var appt = await FindAppointmentAsync(row, ct);
            if (appt is not null)
            {
                row.AppointmentId = appt.Id;
                return await ConfirmAsync(row, zone, ct);
            }
            await MarkUnknownAsync(row);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<Mb.Appointment?> FindAppointmentAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            var client = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.ShopperKey == row.ShopperKey, ct);
            var day = new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)).AddHours(-14);
            var found = await _mb.StaffAppointmentsAsync(client.MindbodyClientId, row.StaffId, day, day.AddHours(52), null, ct);
            return found.FirstOrDefault(a => a.PartnerExternalId == row.Id && !IsCancelledStatus(a.Status?.Value));
        }
        catch (StudioException)
        {
            return null;
        }
    }

    private static bool IsCancelledStatus(string? status) =>
        string.Equals(status, "Cancelled", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "LateCancelled", StringComparison.OrdinalIgnoreCase);

    // ================================================================ claim handling

    /// <summary>The store's refusal of a second claim: a unique/primary-key violation or a lost concurrency race. SQL Server
    /// reports it as <see cref="DbUpdateException"/>; the in-memory provider throws a bare <see cref="ArgumentException"/>.</summary>
    public static bool IsClaimRefusal(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task<(StudioBooking Row, bool Mine)> ClaimBookingAsync(StudioBooking candidate, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        candidate.CreatedUtc = now;
        candidate.UpdatedUtc = now;

        // A cancelled booking may be booked again: its row is taken over (the UpdatedUtc concurrency token lets one caller win).
        var old = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == candidate.Id, ct);
        if (old is not null)
        {
            if (old.State != StudioStates.Cancelled) return (old, false);
            old.State = StudioStates.Pending;
            old.VisitId = null;
            old.AppointmentId = null;
            old.StartUtc = candidate.StartUtc;
            old.EndUtc = candidate.EndUtc;
            old.UpdatedUtc = now;
            var cancellation = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.BookingId == old.Id, ct);
            if (cancellation is not null) _db.StudioCancellations.Remove(cancellation);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (old, true);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                return (await _db.StudioBookings.FirstAsync(b => b.Id == candidate.Id, ct), false);
            }
        }

        _db.StudioBookings.Add(candidate);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (candidate, true);
        }
        catch (Exception ex) when (IsClaimRefusal(ex))
        {
            // The store refused the second claim for the same shopper + booking: meet the first one's row.
            _db.Entry(candidate).State = EntityState.Detached;
            return (await _db.StudioBookings.FirstAsync(b => b.Id == candidate.Id, ct), false);
        }
    }

    /// <summary>Claims the booking. When another request holds the claim, waits for / reconciles with it: either the booking
    /// is already confirmed (returned as <c>Done</c>), or the claim is ours to send the write for (returned as <c>Row</c>).</summary>
    private async Task<(StudioBooking? Row, StudioBooking? Done)> ClaimOrSettleAsync(StudioBooking candidate, StudioClient client, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (row, mine) = await ClaimBookingAsync(candidate, ct);
            if (mine) return (row, null);
            var outcome = await SettleExistingAsync(row, client, ct);
            if (outcome.Done is not null) return (null, outcome.Done);
            if (outcome.Row is not null) return (outcome.Row, null);
            // the other request released its claim (the studio refused it): claim again
        }
        throw new StudioException(409, "Your booking is still being processed; try again in a moment.");
    }

    /// <summary>A claim that already exists: Confirmed is a success; otherwise wait for / reconcile with Mindbody, and
    /// take the claim over only once it is stale.</summary>
    private async Task<(StudioBooking? Row, StudioBooking? Done)> SettleExistingAsync(StudioBooking row, StudioClient client, CancellationToken ct)
    {
        if (row.State == StudioStates.Confirmed) return (null, row);
        for (var i = 0; i < 8; i++) // the first request may still be running: give it a moment
        {
            await Task.Delay(500, ct);
            _db.Entry(row).State = EntityState.Detached;
            var latest = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == row.Id, ct);
            if (latest is null) return (null, null); // released
            row = latest;
            if (row.State == StudioStates.Confirmed) return (null, row);
            if (row.State == StudioStates.Cancelled) break;
        }

        if (row.State != StudioStates.Cancelled)
        {
            // Did the write land at Mindbody?
            if (row.Kind == ClassKind)
            {
                var visit = await FindVisitAsync(row, client, ct);
                if (visit is not null) { row.VisitId = visit.Id; return (null, await ConfirmRowAsync(row, ct)); }
            }
            else
            {
                var appt = await FindAppointmentAsync(row, ct);
                if (appt is not null) { row.AppointmentId = appt.Id; return (null, await ConfirmRowAsync(row, ct)); }
            }
        }

        var age = _time.GetUtcNow().UtcDateTime - row.UpdatedUtc;
        if (row.State != StudioStates.Cancelled && age < StaleClaim)
            throw new StudioException(409, "Your booking is still being processed; try again in a moment.");

        // Stale or cancelled meanwhile: take it over (concurrency token: only one caller succeeds).
        row.State = StudioStates.Pending;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw new StudioException(409, "Your booking is still being processed; try again in a moment.");
        }
        return (row, null);
    }

    private async Task<StudioBooking> ConfirmRowAsync(StudioBooking row, CancellationToken ct)
    {
        row.State = StudioStates.Confirmed;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        return row;
    }

    private async Task<BookingResponse> ConfirmAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct) =>
        ToResponse(await ConfirmRowAsync(row, ct), zone);

    private async Task ReleaseAsync(StudioBooking row)
    {
        try
        {
            _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release booking claim {BookingId}", row.Id);
            _db.ChangeTracker.Clear();
        }
    }

    private async Task MarkUnknownAsync(StudioBooking row)
    {
        row.State = StudioStates.Unknown;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private static BookingResponse ToResponse(StudioBooking row, TimeZoneInfo zone) =>
        new(row.Id, row.Kind, row.State, InSite(row.StartUtc, zone), InSite(row.EndUtc, zone));

    // ================================================================ 4. cancel

    public Task<BookingResponse> CancelClassBookingAsync(string? userName, string bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, ClassKind, ct);

    public Task<BookingResponse> CancelAppointmentBookingAsync(string? userName, string bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, AppointmentKind, ct);

    private async Task<BookingResponse> CancelAsync(string? userName, string bookingId, string kind, CancellationToken ct)
    {
        var shopperKey = ShopperKey(userName);
        var zone = await _mb.SiteZoneAsync(ct);
        // Only the caller's own booking of this kind; anything else looks like it does not exist.
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == bookingId && b.ShopperKey == shopperKey && b.Kind == kind, ct)
                  ?? throw new StudioException(404, "Booking not found.");
        if (row.State == StudioStates.Cancelled) return ToResponse(row, zone);
        if (row.State != StudioStates.Confirmed) throw new StudioException(409, "That booking is not confirmed yet.");
        if (row.StartUtc <= _time.GetUtcNow().UtcDateTime) throw new StudioException(409, "That booking has already started and can no longer be cancelled.");

        var client = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.ShopperKey == shopperKey, ct);

        // Claim the cancellation; a second caller meets the same row and falls through to the (idempotent) settle path.
        _db.StudioCancellations.Add(new StudioCancellation { BookingId = row.Id, CreatedUtc = _time.GetUtcNow().UtcDateTime });
        var claimed = true;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsClaimRefusal(ex))
        {
            claimed = false;
            _db.ChangeTracker.Entries<StudioCancellation>().ToList().ForEach(e => e.State = EntityState.Detached);
        }

        try
        {
            if (!claimed && await IsGoneAsync(row, client, ct)) return await FinishCancelAsync(row, zone, ct);
            if (kind == ClassKind)
                await _mb.RemoveClientFromClassAsync(client.MindbodyClientId!, row.ClassId!.Value, row.VisitId, ct);
            else
                await _mb.CancelAppointmentAsync(row.AppointmentId!.Value, ct);
            return await FinishCancelAsync(row, zone, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            if (await IsGoneAsync(row, client, ct)) return await FinishCancelAsync(row, zone, ct);
            throw; // claim stays: the shopper's retry meets it, re-checks Mindbody and sends again
        }
        catch (StudioException)
        {
            if (await IsGoneAsync(row, client, ct)) return await FinishCancelAsync(row, zone, ct);
            await ReleaseCancellationAsync(row.Id);
            throw;
        }
    }

    private async Task<BookingResponse> FinishCancelAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        row.State = StudioStates.Cancelled;
        row.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        return ToResponse(row, zone);
    }

    private async Task ReleaseCancellationAsync(string bookingId)
    {
        try
        {
            var claim = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.BookingId == bookingId);
            if (claim is not null)
            {
                _db.StudioCancellations.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>True when Mindbody no longer holds the booking (visit absent / appointment cancelled).</summary>
    private async Task<bool> IsGoneAsync(StudioBooking row, StudioClient client, CancellationToken ct)
    {
        try
        {
            if (row.Kind == ClassKind)
                return await FindVisitAsync(row, client, ct) is null;
            var day = new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)).AddHours(-14);
            var found = await _mb.StaffAppointmentsAsync(null, null, day, day.AddHours(52), [row.AppointmentId!.Value], ct);
            var appt = found.FirstOrDefault(a => a.Id == row.AppointmentId);
            return appt is null || IsCancelledStatus(appt.Status?.Value);
        }
        catch (StudioException)
        {
            return false;
        }
    }
}
