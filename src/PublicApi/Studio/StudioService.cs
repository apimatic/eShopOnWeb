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
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio features. Every write follows: claim (a row in our own database, refused by its primary key
/// on a second caller) -> Mindbody call -> record the result; unknown outcomes are settled by re-reading.
/// </summary>
public class StudioService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(28);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(20);
    private const int MaxSpanDays = 31;
    private const int DefaultSessionMinutes = 60;

    private readonly MindbodyGateway _mb;
    private readonly SiteFacts _facts;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, SiteFacts facts, CatalogContext db, UserManager<ApplicationUser> users,
        TimeProvider time, ILogger<StudioService> logger)
    {
        _mb = mb;
        _facts = facts;
        _db = db;
        _users = users;
        _time = time;
        _logger = logger;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Bounds the whole request (all Mindbody calls in it) to one budget.</summary>
    private async Task<T> RunAsync<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
    }

    internal static string Fmt(DateTimeOffset d) => d.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// Mindbody sends class times as the studio's own clock time without an offset; the SDK reads them as UTC.
    /// Reinterpret the clock time as site-local and attach the real offset for that date.
    /// </summary>
    internal static DateTimeOffset SiteLocal(TimeZoneInfo zone, DateTimeOffset parsed)
    {
        var clock = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(clock, zone.GetUtcOffset(clock));
    }

    /// <summary>Noon UTC on a calendar date: the API compares the date only, so the date survives any zone.</summary>
    private static DateTimeOffset QueryDate(DateOnly d) => new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);

    private DateOnly SiteToday(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);

    private static (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var f = from ?? today;
        var t = to ?? f.AddDays(7);
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MaxSpanDays) throw new StudioException(400, $"The range may span at most {MaxSpanDays} days.");
        return (f, t);
    }

    private static bool IsBookable(Class c, DateTimeOffset endLocal, DateTimeOffset now) =>
        c.Id is not null
        && c.IsCanceled != true
        && c.Active != false
        && c.IsAvailable != false
        && !(c.MaxCapacity is { } cap && (c.TotalBooked ?? 0) >= cap)
        && endLocal > now;

    // ---------------------------------------------------------------- 1. classes

    public Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct) => RunAsync(ct, async c =>
    {
        var zone = await _facts.GetZoneAsync(c);
        var (f, t) = Range(from, to, SiteToday(zone));
        var now = _time.GetUtcNow();

        var (items, total, partial) = await SiteFacts.WalkAsync<Class>(async (offset, limit) =>
        {
            var r = await _mb.ReadAsync("GetClasses", (token, k) => _mb.Client.ClassApi.GetClasses(
                new GetClassesOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = token,
                    RequestStartDateTime = QueryDate(f), RequestEndDateTime = QueryDate(t),
                    RequestHideCanceledClasses = true, RequestSchedulingWindow = true,
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: k), c);
            return (r.Classes, r.PaginationResponse);
        });

        var dtos = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
        foreach (var cls in items)
        {
            if (cls.StartDateTime is not { } s || cls.EndDateTime is not { } e) continue;
            var start = SiteLocal(zone, s);
            var end = SiteLocal(zone, e);
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < f || day > t || !IsBookable(cls, end, now)) continue;
            dtos.Add((start, ToDto(cls, start, end)));
        }

        return new StudioClassListResponse(f.ToString("yyyy-MM-dd"), t.ToString("yyyy-MM-dd"),
            dtos.OrderBy(d => d.Start.UtcDateTime).Select(d => d.Dto).ToList(), partial, total);
    });

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end) => new(
        c.Id!.Value, c.ClassDescription?.Name, Fmt(start), Fmt(end), c.Location?.Id, c.Location?.Name,
        c.Staff?.Name ?? c.Staff?.DisplayName, c.MaxCapacity, c.TotalBooked);

    // ---------------------------------------------------------------- 2. session times

    public Task<StudioSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct) => RunAsync(ct, async c =>
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxSpanDays) throw new StudioException(400, $"The range may span at most {MaxSpanDays} days.");

        var zone = await _facts.GetZoneAsync(c);
        var type = await FindSessionTypeAsync(sessionTypeId, c);
        var grid = await GetSessionGridAsync(sessionTypeId, c);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : DefaultSessionMinutes);

        var slots = new List<StudioSlotDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            foreach (var time in grid)
            {
                var clock = d.ToDateTime(TimeOnly.FromTimeSpan(time), DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(clock)) continue;
                var start = new DateTimeOffset(clock, zone.GetUtcOffset(clock));
                var endClock = start.UtcDateTime.Add(length);
                var end = TimeZoneInfo.ConvertTime(new DateTimeOffset(endClock, TimeSpan.Zero), zone);
                slots.Add(new StudioSlotDto(Fmt(start), Fmt(end)));
            }
        }
        return new StudioSlotsResponse(sessionTypeId, from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), slots);
    });

    private async Task<SessionType> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await _facts.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == id)
            ?? throw new StudioException(404, $"Session type {id} is not offered by the studio.");
        // one-to-one sessions only: class and enrollment types have no appointment times
        if (type.Type is not { } kind || !kind.Is("Appointment"))
            throw new StudioException(422, $"Session type {id} is not a one-to-one session.");
        return type;
    }

    private async Task<List<TimeSpan>> GetSessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.ReadAsync("GetActiveSessionTimes", (token, k) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: k), ct);
        var forType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId);
        var result = new List<TimeSpan>();
        foreach (var s in forType?.ActiveSessionTimes ?? [])
        {
            if (!TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))
                throw new StudioException(502, "The studio returned a session time that could not be read.");
            result.Add(t);
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ---------------------------------------------------------------- studio client

    /// <summary>
    /// The store refusing a second claim: SQL Server raises DbUpdateException, the in-memory provider
    /// raises ArgumentException ("an item with the same key has already been added").
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static string Key(string userName) => userName.Trim().ToUpperInvariant();

    private static List<string> MissingDetails(ClientDetails d)
    {
        var missing = new List<string>();
        void Need(string name, bool ok) { if (!ok) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(d.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d.LastName));
        Need("homeLocationId", d.HomeLocationId is not null);
        Need("addressLine1", !string.IsNullOrWhiteSpace(d.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d.City));
        Need("state", !string.IsNullOrWhiteSpace(d.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d.PostalCode));
        Need("birthDate", d.BirthDate is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d.ReferredBy));
        return missing;
    }

    /// <summary>The studio client id for an eShop user; created once, from the first booking's details.</summary>
    private async Task<string> EnsureClientAsync(string userName, ClientDetails details, bool allowCreate, CancellationToken ct)
    {
        var key = Key(userName);
        var row = await _db.StudioClients.FirstOrDefaultAsync(x => x.UserName == key, ct);
        if (row is { Status: StudioClient.Active, MindbodyClientId: { } id }) return id;

        var missing = MissingDetails(details);
        if (row is null && !allowCreate)
            throw new StudioException(422, $"'{userName}' is not a studio client yet.");
        if (missing.Count > 0)
            throw new StudioException(400, "The first booking needs these client details: " + string.Join(", ", missing) + ".");

        var user = await _users.FindByNameAsync(userName)
            ?? throw new StudioException(404, $"Shopper '{userName}' was not found.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new StudioException(422, "The shopper has no email address to register with the studio.");

        // validate against what the studio offers, before any write
        var locations = await _facts.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == details.HomeLocationId))
            throw new StudioException(422, $"Location {details.HomeLocationId} is not a studio location.");
        var referrals = await _facts.GetReferralTypesAsync(ct);
        if (!referrals.Contains(details.ReferredBy!, StringComparer.OrdinalIgnoreCase))
            throw new StudioException(422, "'referredBy' must be one of: " + string.Join(", ", referrals) + ".");
        var required = await _facts.GetRequiredFieldsAsync(ct);
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation" };
        var unmet = required.Where(r => !mapped.Contains(r)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unmet) + ".");

        // claim: the primary key refuses a second first-booking for the same shopper
        if (row is null)
        {
            row = new StudioClient { UserName = key, Status = StudioClient.Pending, CreatedUtc = _time.GetUtcNow().UtcDateTime };
            _db.StudioClients.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(row).State = EntityState.Detached;
                row = await _db.StudioClients.FirstAsync(x => x.UserName == key, ct);
                if (row.Status == StudioClient.Active && row.MindbodyClientId is { } won) return won;
                if (_time.GetUtcNow().UtcDateTime - row.CreatedUtc < StaleClaim)
                {
                    for (var i = 0; i < 20 && row.Status == StudioClient.Pending; i++)
                    {
                        await Task.Delay(500, ct);
                        await _db.Entry(row).ReloadAsync(ct);
                    }
                    if (row.Status == StudioClient.Active && row.MindbodyClientId is { } settled) return settled;
                    if (_time.GetUtcNow().UtcDateTime - row.CreatedUtc < StaleClaim)
                        throw new StudioException(409, "Your studio registration is in progress, try again.");
                }
            }
        }

        // We own (or took over) the claim: adopt an existing studio client, else create one.
        var clientId = await FindClientAsync(details, user.Email, ct);
        if (clientId is null)
        {
            try
            {
                var added = await _mb.WriteAsync("AddClient", (token, ro, k) => _mb.Client.ClientApi.AddClient(
                    new AddClientOperationRequest
                    {
                        SiteId = _mb.SiteId, Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = details.FirstName!.Trim(), LastName = details.LastName!.Trim(), Email = user.Email,
                            AddressLine1 = details.AddressLine1, City = details.City, State = details.State,
                            PostalCode = details.PostalCode, MobilePhone = details.MobilePhone, ReferredBy = details.ReferredBy,
                            BirthDate = new DateTimeOffset(DateTime.SpecifyKind(details.BirthDate!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero),
                            HomeLocation = new Location { Id = details.HomeLocationId },
                        },
                    }, ro, k), ct);
                clientId = added.Client?.Id;
            }
            catch (StudioUnknownOutcomeException)
            {
                // the write may have landed: settle by re-reading before answering
                clientId = await FindClientAsync(details, user.Email, ct)
                    ?? throw new StudioException(504, "Registering you with the studio could not be confirmed; try again.");
            }
            catch (StudioException ex) when (ex is not StudioUnknownOutcomeException)
            {
                // refused as a duplicate? adopt the existing client; otherwise release the claim
                clientId = await FindClientAsync(details, user.Email, ct);
                if (clientId is null)
                {
                    _db.StudioClients.Remove(row);
                    await _db.SaveChangesAsync(ct);
                    throw;
                }
            }
            if (string.IsNullOrWhiteSpace(clientId))
                throw new StudioException(502, "The studio did not return a client id.");
        }

        row.MindbodyClientId = clientId;
        row.Status = StudioClient.Active;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Studio client linked for a shopper");
        return clientId;
    }

    private async Task<string?> FindClientAsync(ClientDetails details, string email, CancellationToken ct)
    {
        var r = await _mb.ReadAsync("GetClientDuplicates", (token, k) => _mb.Client.ClientApi.GetClientDuplicates(
            new GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token,
                RequestFirstName = details.FirstName!.Trim(), RequestLastName = details.LastName!.Trim(), RequestEmail = email,
            }, cancellationToken: k), ct);
        return r.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Id))?.Id;
    }

    // ---------------------------------------------------------------- 3a. class booking

    private async Task<(Class Cls, DateTimeOffset Start, DateTimeOffset End)> LoadClassAsync(int classId, bool shopperView, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = SiteToday(zone);
        var r = await _mb.ReadAsync("GetClasses", (token, k) => _mb.Client.ClassApi.GetClasses(
            new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestClassIds = [classId],
                RequestStartDateTime = QueryDate(today.AddDays(-1)), RequestEndDateTime = QueryDate(today.AddDays(366)),
                RequestHideCanceledClasses = shopperView ? true : null,
                RequestSchedulingWindow = shopperView ? true : null,
            }, cancellationToken: k), ct);
        var cls = r.Classes?.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, $"Class {classId} is not available to book.");
        if (cls.StartDateTime is not { } s || cls.EndDateTime is not { } e)
            throw new StudioException(502, "The studio returned a class without times.");
        var start = SiteLocal(zone, s);
        var end = SiteLocal(zone, e);
        if (!IsBookable(cls, end, _time.GetUtcNow()))
            throw new StudioException(409, $"Class {classId} cannot be booked (cancelled, full, over or not open).");
        return (cls, start, end);
    }

    public Task<StudioBookingDto> BookClassAsync(string userName, BookClassRequest req, CancellationToken ct) =>
        BookClassCoreAsync(userName, req, req.ClassId, shopperView: true, allowCreate: true, ct);

    public Task<StudioBookingDto> BookClassForShopperAsync(AdminBookClassRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.UserName)) throw new StudioException(400, "'userName' is required.");
        return BookClassCoreAsync(req.UserName!, req, req.ClassId, shopperView: false, allowCreate: true, ct);
    }

    private Task<StudioBookingDto> BookClassCoreAsync(string userName, ClientDetails details, int? classId, bool shopperView, bool allowCreate, CancellationToken ct) => RunAsync(ct, async c =>
    {
        if (classId is null or <= 0) throw new StudioException(400, "'classId' is required.");
        var zone = await _facts.GetZoneAsync(c);
        // an existing client needs no details; EnsureClientAsync only demands them for a first booking
        var clientId = await EnsureClientAsync(userName, details, allowCreate, c);
        var (cls, start, end) = await LoadClassAsync(classId.Value, shopperView, zone, c);

        var row = new StudioBooking
        {
            ClaimKey = $"class:{clientId}:{classId}", Id = Guid.NewGuid(), UserName = userName, Kind = StudioBooking.KindClass,
            MindbodyClientId = clientId, ClassId = classId, LocationId = cls.Location?.Id,
            StartUtc = start.UtcDateTime, EndUtc = end.UtcDateTime, Status = StudioBooking.Pending,
            CreatedUtc = _time.GetUtcNow().UtcDateTime,
        };

        var claim = await ClaimBookingAsync(row, c);
        if (claim.Replay is { } replay) return ToBookingDto(replay, zone);
        row = claim.Row;

        if (claim.TakenOver)
        {
            // an earlier attempt left a pending claim: it may already have booked the class
            var visitId = await FindClassVisitAsync(clientId, classId.Value, zone, row, c);
            if (visitId is not null) return ToBookingDto(await ConfirmAsync(row, visitId, c), zone);
        }

        AddClientToClassResponse response;
        try
        {
            response = await _mb.WriteAsync("AddClientToClass", (token, ro, k) => _mb.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId.Value },
                }, ro, k), c);
        }
        catch (StudioUnknownOutcomeException)
        {
            var visitId = await FindClassVisitAsync(clientId, classId.Value, zone, row, c);
            if (visitId is not null) return ToBookingDto(await ConfirmAsync(row, visitId, c), zone);
            throw; // stays Pending: a retry settles it
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, c);
            throw;
        }

        if (response.Visit?.WaitlistEntryId is not null || response.Visit?.Id is null)
        {
            await ReleaseAsync(row, c);
            throw new StudioException(409, "The class is full; you were not booked.");
        }
        return ToBookingDto(await ConfirmAsync(row, response.Visit.Id, c), zone);
    });

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, TimeZoneInfo zone, StudioBooking row, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone).DateTime);
        var r = await _mb.ReadAsync("GetClientSchedule", (token, k) => _mb.Client.ClientApi.GetClientSchedule(
            new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = QueryDate(day), RequestEndDate = QueryDate(day),
            }, cancellationToken: k), ct);
        var visit = r.Visits?.FirstOrDefault(v => v.ClassId == classId && v.ClientId == clientId
            && v.LateCancelled != true && !(v.AppointmentStatus is { } st && (st.Is("Cancelled") || st.Is("LateCancelled"))));
        return visit?.Id;
    }

    // ---------------------------------------------------------------- claims

    private sealed record ClaimResult(StudioBooking Row, StudioBooking? Replay, bool TakenOver);

    /// <summary>
    /// Insert the claim row. The primary key refuses the second caller; that caller replays a confirmed booking,
    /// waits for an in-flight one, or takes over a stale claim.
    /// </summary>
    private async Task<ClaimResult> ClaimBookingAsync(StudioBooking row, CancellationToken ct)
    {
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return new ClaimResult(row, null, false);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(row).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookings.FirstAsync(b => b.ClaimKey == row.ClaimKey, ct);
        if (existing.Status == StudioBooking.Confirmed) return new ClaimResult(existing, existing, false);

        if (_time.GetUtcNow().UtcDateTime - existing.CreatedUtc < StaleClaim)
        {
            for (var i = 0; i < 20 && existing.Status == StudioBooking.Pending; i++)
            {
                await Task.Delay(500, ct);
                await _db.Entry(existing).ReloadAsync(ct);
            }
            if (existing.Status == StudioBooking.Confirmed) return new ClaimResult(existing, existing, false);
            if (_time.GetUtcNow().UtcDateTime - existing.CreatedUtc < StaleClaim)
                throw new StudioException(409, "This booking is already being processed, try again.");
        }
        return new ClaimResult(existing, null, true);
    }

    private async Task<StudioBooking> ConfirmAsync(StudioBooking row, long? mindbodyId, CancellationToken ct)
    {
        row.MindbodyBookingId = mindbodyId;
        row.Status = StudioBooking.Confirmed;
        await _db.SaveChangesAsync(ct);
        return row;
    }

    private async Task ReleaseAsync(StudioBooking row, CancellationToken ct)
    {
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private static StudioBookingDto ToBookingDto(StudioBooking b, TimeZoneInfo zone)
    {
        DateTimeOffset Local(DateTime utc) => TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);
        return new StudioBookingDto(b.Id, b.Kind, b.ClassId, b.SessionTypeId, b.StaffId, b.LocationId,
            Fmt(Local(b.StartUtc)), Fmt(Local(b.EndUtc)));
    }

    // ---------------------------------------------------------------- 3b. appointment booking

    public Task<StudioBookingDto> BookAppointmentAsync(string userName, BookAppointmentRequest req, CancellationToken ct) => RunAsync(ct, async c =>
    {
        if (req.SessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (req.StartTime is null) throw new StudioException(400, "'startTime' (ISO-8601 with UTC offset) is required.");
        var locationId = req.LocationId ?? req.HomeLocationId;
        var zone = await _facts.GetZoneAsync(c);

        var type = await FindSessionTypeAsync(req.SessionTypeId.Value, c);
        if (type.ResourceRequired == true)
            throw new StudioException(422, "This session type needs a room or resource, which cannot be booked here.");

        var localStart = TimeZoneInfo.ConvertTime(req.StartTime.Value, zone);
        var grid = await GetSessionGridAsync(req.SessionTypeId.Value, c);
        if (localStart.Second != 0 || !grid.Contains(localStart.TimeOfDay))
            throw new StudioException(422, "That is not a start time the studio offers for this session type.");
        if (localStart <= _time.GetUtcNow())
            throw new StudioException(409, "That session time has already passed.");

        var clientId = await EnsureClientAsync(userName, req, allowCreate: true, c);
        if (locationId is null) throw new StudioException(400, "'locationId' is required.");
        var locations = await _facts.GetLocationsAsync(c);
        if (!locations.Any(l => l.Id == locationId)) throw new StudioException(422, $"Location {locationId} is not a studio location.");

        // a trainer who is free at that time, location and session type
        // Mindbody honours the offset on a query/body date-time, so pass the true instant
        var (trainers, _, partialTrainers) = await SiteFacts.WalkAsync<Staff>(async (offset, limit) =>
        {
            var r = await _mb.ReadAsync("GetStaff", (token, k) => _mb.Client.StaffApi.GetStaff(
                new GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = token, RequestLocationId = locationId,
                    RequestSessionTypeId = req.SessionTypeId, RequestStartDateTime = localStart,
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: k), c);
            return (r.StaffMembers, r.PaginationResponse);
        });
        Staff? trainer = req.StaffId is { } wanted
            ? trainers.FirstOrDefault(t => t.Id == wanted)
            : trainers.FirstOrDefault(t => t.Id is not null);
        if (trainer?.Id is null)
        {
            if (partialTrainers) throw new StudioException(503, "Trainer availability could not be read completely.");
            throw new StudioException(409, req.StaffId is null
                ? "No trainer is available at that time."
                : $"Trainer {req.StaffId} is not available at that time.");
        }

        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : DefaultSessionMinutes);
        var clockStart = new DateTimeOffset(DateTime.SpecifyKind(localStart.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);
        var endUtc = localStart.UtcDateTime.Add(length);
        var row = new StudioBooking
        {
            ClaimKey = $"appt:{clientId}:{req.SessionTypeId}:{localStart.UtcDateTime:yyyyMMddHHmm}", Id = Guid.NewGuid(),
            UserName = userName, Kind = StudioBooking.KindAppointment, MindbodyClientId = clientId,
            SessionTypeId = req.SessionTypeId, StaffId = trainer.Id, LocationId = locationId,
            StartUtc = localStart.UtcDateTime, EndUtc = endUtc, Status = StudioBooking.Pending,
            CreatedUtc = _time.GetUtcNow().UtcDateTime,
        };

        var claim = await ClaimBookingAsync(row, c);
        if (claim.Replay is { } replay) return ToBookingDto(replay, zone);
        row = claim.Row;

        if (claim.TakenOver)
        {
            var found = await FindAppointmentAsync(row, zone, c);
            if (found is not null) return ToBookingDto(await ConfirmAsync(row, found.Id, c), zone);
        }

        try
        {
            var response = await _mb.WriteAsync("AddAppointment", (token, ro, k) => _mb.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId, LocationId = locationId.Value, SessionTypeId = req.SessionTypeId,
                        // Verified against the sandbox: AddAppointment reads the clock time of its date-time and ignores a
                        // +00:00 offset (any other offset is converted and misses the staff schedule), so send the
                        // site-local clock time at +00:00. GetStaff, by contrast, honours the true offset (above).
                        StaffId = trainer.Id, StartDateTime = clockStart,
                        EndDateTime = clockStart.Add(length),
                        PartnerExternalId = row.Id.ToString("N"),
                    },
                }, ro, k), c);
            if (response.Appointment?.Id is null)
                throw new StudioUnknownOutcomeException("The studio did not return the appointment.");
            return ToBookingDto(await ConfirmAsync(row, response.Appointment.Id, c), zone);
        }
        catch (StudioUnknownOutcomeException)
        {
            var found = await FindAppointmentAsync(row, zone, c);
            if (found is not null) return ToBookingDto(await ConfirmAsync(row, found.Id, c), zone);
            throw;
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException)
        {
            await ReleaseAsync(row, c);
            throw;
        }
    });

    private async Task<Appointment?> FindAppointmentAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone).DateTime);
        var r = await _mb.ReadAsync("GetStaffAppointments", (token, k) => _mb.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestClientId = row.MindbodyClientId,
                RequestStartDate = QueryDate(day), RequestEndDate = QueryDate(day),
            }, cancellationToken: k), ct);
        var live = r.Appointments?.Where(a => !IsCancelled(a)).ToList() ?? [];
        return live.FirstOrDefault(a => a.PartnerExternalId == row.Id.ToString("N"))
            ?? live.FirstOrDefault(a => a.ClientId == row.MindbodyClientId && a.SessionTypeId == row.SessionTypeId
                && a.StartDateTime is { } s && SiteLocal(zone, s).UtcDateTime == row.StartUtc);
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is { } st && (st.Is("Cancelled") || st.Is("LateCancelled"));

    // ---------------------------------------------------------------- 4. cancel

    public Task<StudioCancelResponse> CancelAsync(string userName, Guid bookingId, string kind, CancellationToken ct) => RunAsync(ct, async c =>
    {
        var zone = await _facts.GetZoneAsync(c);
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == bookingId && b.Kind == kind, c);
        if (row is null || !string.Equals(row.UserName, userName, StringComparison.OrdinalIgnoreCase))
        {
            // a repeated DELETE after success finds only the tombstone
            var tomb = await _db.StudioCancellations.FirstOrDefaultAsync(t => t.BookingId == bookingId, c);
            if (tomb is { Status: StudioCancellation.Completed } && string.Equals(tomb.UserName, userName, StringComparison.OrdinalIgnoreCase))
                return new StudioCancelResponse(bookingId, "cancelled");
            throw new StudioException(404, "Booking not found.");
        }
        if (row.Status != StudioBooking.Confirmed || row.MindbodyBookingId is null)
            throw new StudioException(409, "The booking is still being processed.");

        var claim = new StudioCancellation
        {
            BookingId = bookingId, UserName = row.UserName, Status = StudioCancellation.InProgress,
            CreatedUtc = _time.GetUtcNow().UtcDateTime,
        };
        _db.StudioCancellations.Add(claim);
        try
        {
            await _db.SaveChangesAsync(c);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.StudioCancellations.FirstAsync(t => t.BookingId == bookingId, c);
            if (existing.Status == StudioCancellation.Completed) return new StudioCancelResponse(bookingId, "cancelled");
            if (_time.GetUtcNow().UtcDateTime - existing.CreatedUtc < StaleClaim)
                throw new StudioException(409, "This cancellation is already being processed, try again.");
            claim = existing; // stale: settle it ourselves
        }

        try
        {
            if (kind == StudioBooking.KindClass)
            {
                await _mb.WriteAsync("RemoveClientFromClass", (token, ro, k) => _mb.Client.ClassApi.RemoveClientFromClass(
                    new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId, Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId, VisitId = (int?)row.MindbodyBookingId,
                        },
                    }, ro, k), c);
            }
            else
            {
                await _mb.WriteAsync("UpdateAppointment", (token, ro, k) => _mb.Client.AppointmentApi.UpdateAppointment(
                    new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId, Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = row.MindbodyBookingId.Value, Execute = "cancel" },
                    }, ro, k), c);
            }
        }
        catch (StudioUnknownOutcomeException)
        {
            if (!await StillBookedAsync(row, zone, c)) return await CompleteCancelAsync(row, claim, c);
            throw; // unknown: the tombstone stays InProgress and a retry settles it
        }
        catch (StudioException)
        {
            if (!await StillBookedSafeAsync(row, zone, c)) return await CompleteCancelAsync(row, claim, c);
            _db.StudioCancellations.Remove(claim);
            await _db.SaveChangesAsync(c);
            throw;
        }
        return await CompleteCancelAsync(row, claim, c);
    });

    private async Task<bool> StillBookedSafeAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        try { return await StillBookedAsync(row, zone, ct); }
        catch (StudioException) { return true; }
    }

    private async Task<bool> StillBookedAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        if (row.Kind == StudioBooking.KindClass)
            return await FindClassVisitAsync(row.MindbodyClientId, row.ClassId!.Value, zone, row, ct) is not null;
        var a = await FindAppointmentAsync(row, zone, ct);
        return a is not null;
    }

    private async Task<StudioCancelResponse> CompleteCancelAsync(StudioBooking row, StudioCancellation claim, CancellationToken ct)
    {
        claim.Status = StudioCancellation.Completed;
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(ct);
        return new StudioCancelResponse(row.Id, "cancelled");
    }

    // ---------------------------------------------------------------- 5. trainers

    public Task<StudioTrainersResponse> ListTrainersAsync(CancellationToken ct) => RunAsync(ct, async c =>
    {
        var (items, total, partial) = await SiteFacts.WalkAsync<Staff>(async (offset, limit) =>
        {
            var r = await _mb.ReadAsync("GetStaff", (token, k) => _mb.Client.StaffApi.GetStaff(
                new GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = token, RequestIncludeInactive = true,
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: k), c);
            return (r.StaffMembers, r.PaginationResponse);
        });
        var trainers = items
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Active ?? false,
                s.ClassTeacher ?? false, s.AppointmentInstructor ?? false, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl))
            .ToList();
        return new StudioTrainersResponse(trainers, partial, total);
    });
}
