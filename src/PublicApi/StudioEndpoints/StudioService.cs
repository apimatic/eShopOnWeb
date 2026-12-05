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
using ClientRequests = MindbodyPublicApi.Requests.ClientApi;
using StaffRequests = MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features. Scoped (it uses the catalog database for claims and ownership).</summary>
public class StudioService
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // =========================================================================================
    // F1 classes
    // =========================================================================================

    public async Task<StudioClassListResponse> ListClasses(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var facts = await _mb.GetFacts(ct);
        var today = StudioTime.Today(facts.Zone);
        var start = from ?? (to.HasValue && to.Value < today ? to.Value : today);
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > 31) throw new StudioException(400, "The range may cover at most 31 days.");

        var (classes, truncated, _) = await FetchClasses(null, start, end, ct);
        var now = DateTimeOffset.UtcNow;
        var windowStart = StudioTime.StartOfDay(start, facts.Zone);
        var windowEnd = StudioTime.StartOfDay(end.AddDays(1), facts.Zone);
        var list = new List<(DateTimeOffset s, StudioClassDto dto)>();
        foreach (var c in classes)
        {
            if (!Attendable(c, facts.Zone, now, relaxActive: false, out var s, out var e)) continue;
            if (e <= windowStart || s >= windowEnd) continue;
            list.Add((s, ToDto(c, s, e, facts.Zone)));
        }
        return new StudioClassListResponse(start, end, list.OrderBy(x => x.s).Select(x => x.dto).ToList(), truncated);
    }

    private async Task<(List<Class> Items, bool Truncated, int? Total)> FetchClasses(int? classId, DateOnly start, DateOnly end, CancellationToken ct)
    {
        return await _mb.Walk<Class>("GetClasses", async (token, limit, offset) =>
        {
            var r = await _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClassIds = classId.HasValue ? [classId.Value] : null,
                RequestStartDateTime = StudioTime.DateOnWire(start),
                RequestEndDateTime = StudioTime.DateOnWire(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);
    }

    /// <summary>The classes a shopper can attend (admin: hidden classes too).</summary>
    private static bool Attendable(Class c, TimeZoneInfo zone, DateTimeOffset now, bool relaxActive, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (!c.Id.HasValue || !c.StartDateTime.HasValue || !c.EndDateTime.HasValue) return false;
        if (!relaxActive && c.Active != true) return false;
        if (c.IsCanceled == true || c.IsAvailable == false) return false;
        start = StudioTime.Instant(c.StartDateTime.Value, zone);
        end = StudioTime.Instant(c.EndDateTime.Value, zone);
        if (end <= now) return false;
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked.Value >= c.MaxCapacity.Value) return false;
        if (c.WebCapacity is > 0 && c.WebBooked.HasValue && c.WebBooked.Value >= c.WebCapacity.Value) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, DateTimeOffset s, DateTimeOffset e, TimeZoneInfo zone)
    {
        int? left = c.MaxCapacity.HasValue && c.TotalBooked.HasValue ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null;
        var trainer = c.Staff?.DisplayName ?? c.Staff?.Name ?? string.Join(' ', new[] { c.Staff?.FirstName, c.Staff?.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description, c.Location?.Id, c.Location?.Name,
            string.IsNullOrWhiteSpace(trainer) ? null : trainer,
            StudioTime.ToSite(s, zone), StudioTime.ToSite(e, zone), left);
    }

    // =========================================================================================
    // F2 session times
    // =========================================================================================

    public async Task<StudioSlotListResponse> ListSlots(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (!sessionTypeId.HasValue) throw new StudioException(400, "'sessionTypeId' is required.");
        if (!from.HasValue || !to.HasValue) throw new StudioException(400, "'from' and 'to' are required.");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber > 366) throw new StudioException(400, "The range may cover at most 366 days.");
        var facts = await _mb.GetFacts(ct);
        if (!facts.SessionTypes.TryGetValue(sessionTypeId.Value, out var type))
            throw new StudioException(404, "That session type is not offered.");
        var times = await ActiveTimes(sessionTypeId.Value, ct);
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;
        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var clock = day.ToDateTime(t);
                if (facts.Zone.IsInvalidTime(clock)) continue;
                var start = StudioTime.FromLocalClock(clock, facts.Zone);
                slots.Add(new StudioSlotDto(start, start.AddMinutes(minutes).ToOffset(start.Offset)));
            }
        }
        return new StudioSlotListResponse(sessionTypeId.Value, slots);
    }

    private async Task<List<TimeOnly>> ActiveTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.Read("GetActiveSessionTimes", token => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            { SiteId = _mb.SiteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId] }, cancellationToken: ct), ct);
        var raw = r.SessionTypeActiveSessionTimes?.Where(x => x.SessionTypeId == sessionTypeId).SelectMany(x => x.ActiveSessionTimes ?? []).ToList() ?? [];
        var result = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) result.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) result.Add(TimeOnly.FromDateTime(dt));
        }
        return result.ToList();
    }

    // =========================================================================================
    // Studio client (created once per eShop identity)
    // =========================================================================================

    private static readonly string[] HeldFields =
    [
        "FirstName", "LastName", "Email", "AddressLine1", "Address", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
        "ReferredBy", "HomeLocation", "HomeLocationId"
    ];

    private async Task<string> EnsureClient(string user, StudioClientDetails details, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + Budget;
        StudioClient? row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
        while (true)
        {
            if (row is { State: StudioClient.READY, MindbodyClientId: not null }) return row.MindbodyClientId;

            if (row == null)
            {
                var facts = await _mb.GetFacts(ct);
                await ValidateNewClient(details, facts, ct);
                var claim = new StudioClient
                {
                    UserName = user,
                    NewId = NewIdFor(user),
                    HomeLocationId = details.HomeLocationId!.Value,
                };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);   // the claim: the primary key refuses a second one
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException)   // ArgumentException: the in-memory store
                {
                    _db.ChangeTracker.Clear();
                    row = await WaitForClient(user, deadline, ct);
                    continue;
                }
                _db.ChangeTracker.Clear();
                return await CreateClient(user, claim, details, facts, ct);
            }

            // Somebody else holds a pending claim: wait for it.
            row = await WaitForClient(user, deadline, ct);
        }
    }

    private async Task<StudioClient?> WaitForClient(string user, DateTimeOffset deadline, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
            if (row == null || row.State == StudioClient.READY) return row;
            if (DateTimeOffset.UtcNow - row.CreatedUtc > StaleClaim)
            {
                // The first caller never settled: settle by re-reading Mindbody with the reference we assigned.
                var found = await FindClientByNewId(row.NewId, CancellationToken.None);
                if (found != null) { await MarkClientReady(user, found); continue; }
                await ReleaseClient(user);
                return null;
            }
            if (DateTimeOffset.UtcNow >= deadline)
                throw new StudioException(409, "Your studio account is still being created; try again in a moment.");
            await Task.Delay(PollInterval, ct);
        }
    }

    private async Task ValidateNewClient(StudioClientDetails d, SiteFacts facts, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("homeLocationId", d.HomeLocationId.HasValue);
        Need("address", !string.IsNullOrWhiteSpace(d.Address));
        Need("city", !string.IsNullOrWhiteSpace(d.City));
        Need("state", !string.IsNullOrWhiteSpace(d.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d.PostalCode));
        Need("birthDate", d.BirthDate.HasValue);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d.ReferredBy));
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (!facts.Locations.ContainsKey(d.HomeLocationId!.Value))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        if (!facts.ReferralTypes.Contains(d.ReferredBy!.Trim()))
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", facts.ReferralTypes) + ".");
        if (d.BirthDate!.Value >= StudioTime.Today(facts.Zone))
            throw new StudioException(400, "birthDate must be in the past.");

        var required = await _mb.Read("GetRequiredClientFields", token => _mb.Client.ClientApi.GetRequiredClientFields(
            new ClientRequests.GetRequiredClientFieldsRequest { SiteId = _mb.SiteId, Authorization = token }, cancellationToken: ct), ct);
        var unmet = (required.RequiredClientFields ?? []).Where(f => !HeldFields.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio also requires these client fields, which this app cannot collect: " + string.Join(", ", unmet) + ". Please contact the front desk.");
    }

    private static string NewIdFor(string user)
    {
        // Deterministic, numeric, and outside the range Mindbody uses for its own ids.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-studio:" + user.ToLowerInvariant()));
        var n = (long)(BitConverter.ToUInt32(hash, 0) % 700_000_000u) + 200_000_000L;
        return n.ToString(CultureInfo.InvariantCulture);
    }

    private async Task<string> CreateClient(string user, StudioClient claim, StudioClientDetails d, SiteFacts facts, CancellationToken ct)
    {
        var (first, last) = NamesFor(user, d);
        var email = user.Contains('@') ? user : null;
        try
        {
            var response = await _mb.Write("AddClient", token => _mb.Client.ClientApi.AddClient(new ClientRequests.AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = d.Address,
                    City = d.City,
                    State = d.State,
                    PostalCode = d.PostalCode,
                    BirthDate = StudioTime.DateOnWire(d.BirthDate!.Value),
                    MobilePhone = d.MobilePhone,
                    ReferredBy = d.ReferredBy,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                    NewId = claim.NewId,
                },
            }, cancellationToken: ct), ct);
            var id = response.Client?.Id ?? await FindClientByNewId(claim.NewId, CancellationToken.None);
            if (id == null) throw new StudioException(503, "The studio did not confirm the new account.");
            await MarkClientReady(user, id);
            _logger.LogInformation("Studio client created for {User}", user);
            return id;
        }
        catch (UnknownOutcomeException)
        {
            // Settle here: re-read by the reference we sent.
            var found = await FindClientByNewId(claim.NewId, CancellationToken.None);
            if (found != null) { await MarkClientReady(user, found); return found; }
            await ReleaseClient(user);
            throw new StudioException(503, "The studio system did not answer; nothing was created, please try again.");
        }
        catch (StudioException ex) when (ex.Status is >= 400 and < 500)
        {
            // The provider may refuse because it exists already (our reference): re-read and carry on.
            var found = await FindClientByNewId(claim.NewId, CancellationToken.None);
            if (found != null) { await MarkClientReady(user, found); return found; }
            await ReleaseClient(user);
            throw new StudioException(ex.Status == 400 ? 409 : ex.Status,
                ex.Status == 400 ? "The studio refused to create your account: " + ex.Message + " If you are already a client, contact the front desk." : ex.Message, ex);
        }
        catch (StudioException)
        {
            await ReleaseClient(user);
            throw;
        }
    }

    private async Task<string?> FindClientByNewId(string newId, CancellationToken ct)
    {
        using var settle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        settle.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var r = await _mb.Read("GetClients", token => _mb.Client.ClientApi.GetClients(new ClientRequests.GetClientsOperationRequest
            { SiteId = _mb.SiteId, Authorization = token, RequestClientIDs = [newId], RequestIncludeInactive = true }, cancellationToken: settle.Token), settle.Token);
            return r.Clients?.FirstOrDefault(c => c.Id == newId)?.Id;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException) { return null; }
    }

    // (ExecuteUpdate/ExecuteDelete are not available on every provider the app runs on, e.g. the in-memory one.)
    private async Task UpdateWhere<T>(IQueryable<T> rows, Action<T> change) where T : class
    {
        var found = await rows.ToListAsync(CancellationToken.None);
        foreach (var r in found) change(r);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { }
        finally { _db.ChangeTracker.Clear(); }
    }

    private async Task DeleteWhere<T>(IQueryable<T> rows) where T : class
    {
        var found = await rows.ToListAsync(CancellationToken.None);
        if (found.Count == 0) return;
        _db.RemoveRange(found);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { }
        finally { _db.ChangeTracker.Clear(); }
    }

    private Task MarkClientReady(string user, string mindbodyId)
        => UpdateWhere(_db.StudioClients.Where(c => c.UserName == user), c => { c.State = StudioClient.READY; c.MindbodyClientId = mindbodyId; });

    private Task ReleaseClient(string user)
        => DeleteWhere(_db.StudioClients.Where(c => c.UserName == user && c.State == StudioClient.PENDING));

    private static (string First, string Last) NamesFor(string user, StudioClientDetails d)
    {
        var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? (local.Length > 0 ? local : "Shopper") : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim();
        return (first, last);
    }

    // =========================================================================================
    // F3 / F6 booking
    // =========================================================================================

    public async Task<(StudioBookingDto Booking, bool Created)> BookClass(string user, ClassBookingRequest req, CancellationToken ct)
    {
        if (!req.ClassId.HasValue) throw new StudioException(400, "'classId' is required.");
        var facts = await _mb.GetFacts(ct);
        var (cls, start, end) = await FindClass(req.ClassId.Value, relaxActive: false, facts, ct);
        var clientId = await EnsureClient(user, req, ct);
        return await ClaimedBooking(user, clientId, StudioBooking.CLASS, $"class:{user}:{cls.Id}", cls.Id!.Value, start, end, facts,
            call: async c =>
            {
                var r = await _mb.Write("AddClientToClass", token => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = cls.Id!.Value, BookAsDropIn = true, SendEmail = false },
                }, cancellationToken: c), c);
                return r.Visit?.Id;
            },
            reread: c => FindClassVisit(clientId, cls.Id!.Value, start, facts, c),
            ct);
    }

    public async Task<(StudioBookingDto Booking, bool Created)> BookClassForShopper(string shopper, int? classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.");
        if (!classId.HasValue) throw new StudioException(400, "'classId' is required.");
        var account = await _users.FindByNameAsync(shopper.Trim());
        if (account?.UserName == null) throw new StudioException(404, "There is no such shopper.");
        var user = account.UserName;
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
        if (row is not { State: StudioClient.READY, MindbodyClientId: not null })
            throw new StudioException(409, "That shopper is not a studio client yet; they must make a first booking themselves.");
        var facts = await _mb.GetFacts(ct);
        var (cls, start, end) = await FindClass(classId.Value, relaxActive: true, facts, ct);
        var clientId = row.MindbodyClientId;
        return await ClaimedBooking(user, clientId, StudioBooking.CLASS, $"class:{user}:{cls.Id}", cls.Id!.Value, start, end, facts,
            call: async c =>
            {
                var r = await _mb.Write("AddClientToClass", token => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = cls.Id!.Value, BookAsDropIn = true, SendEmail = false },
                }, cancellationToken: c), c);
                return r.Visit?.Id;
            },
            reread: c => FindClassVisit(clientId, cls.Id!.Value, start, facts, c),
            ct);
    }

    /// <summary>The class must be one the studio offers (the same predicate the list uses).</summary>
    private async Task<(Class Cls, DateTimeOffset Start, DateTimeOffset End)> FindClass(int classId, bool relaxActive, SiteFacts facts, CancellationToken ct)
    {
        var today = StudioTime.Today(facts.Zone);
        var (classes, _, _) = await FetchClasses(classId, today.AddDays(-1), today.AddDays(366), ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls == null) throw new StudioException(404, "There is no such class in the timetable.");
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        if (!Attendable(cls, facts.Zone, DateTimeOffset.UtcNow, relaxActive, out var s, out var e))
        {
            var instantEnd = cls.EndDateTime.HasValue ? StudioTime.Instant(cls.EndDateTime.Value, facts.Zone) : (DateTimeOffset?)null;
            if (instantEnd <= DateTimeOffset.UtcNow) throw new StudioException(409, "That class has already finished.");
            if (cls.MaxCapacity.HasValue && cls.TotalBooked >= cls.MaxCapacity) throw new StudioException(409, "That class is full.");
            throw new StudioException(404, "That class is not open for booking.");
        }
        return (cls, s, e);
    }

    public async Task<(StudioBookingDto Booking, bool Created)> BookAppointment(string user, AppointmentBookingRequest req, CancellationToken ct)
    {
        if (!req.SessionTypeId.HasValue) throw new StudioException(400, "'sessionTypeId' is required.");
        if (!req.LocationId.HasValue) throw new StudioException(400, "'locationId' is required.");
        if (!req.StartTime.HasValue) throw new StudioException(400, "'startTime' is required (ISO-8601 with offset).");
        var facts = await _mb.GetFacts(ct);
        if (!facts.SessionTypes.TryGetValue(req.SessionTypeId.Value, out var type))
            throw new StudioException(404, "That session type is not offered.");
        if (!facts.Locations.ContainsKey(req.LocationId.Value))
            throw new StudioException(404, "That location is not one of the studio's locations.");
        var start = req.StartTime.Value;
        if (start <= DateTimeOffset.UtcNow) throw new StudioException(400, "startTime must be in the future.");
        var local = TimeZoneInfo.ConvertTime(start, facts.Zone);
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var times = await ActiveTimes(type.Id!.Value, ct);
        if (!times.Contains(new TimeOnly(local.Hour, local.Minute)) || local.Second != 0)
            throw new StudioException(409, "That is not a time a session of this type can start.");

        var day = DateOnly.FromDateTime(local.DateTime);
        var availabilities = (await _mb.Walk<Availability>("GetBookableItems", async (token, limit, offset) =>
        {
            var r = await _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [type.Id!.Value],
                RequestLocationIds = [req.LocationId.Value],
                RequestStaffIds = req.StaffId.HasValue ? [req.StaffId.Value] : null,
                RequestStartDate = StudioTime.DateOnWire(day),
                RequestEndDate = StudioTime.DateOnWire(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct));
        if (availabilities.Truncated) throw new StudioException(503, "The trainers' availability could not be read completely; try again.");
        var end = start.AddMinutes(minutes);
        var chosen = availabilities.Items.FirstOrDefault(a =>
            a.Staff?.Id != null && a.StartDateTime.HasValue && a.EndDateTime.HasValue
            && StudioTime.FromLocalClock(a.StartDateTime.Value.DateTime, facts.Zone) <= start
            && start <= StudioTime.FromLocalClock((a.BookableEndDateTime ?? a.EndDateTime.Value).DateTime, facts.Zone));   // BookableEndDateTime is the LAST START time
        if (chosen == null)
            throw new StudioException(409, req.StaffId.HasValue ? "That trainer is not free at that time." : "No trainer is free at that time.");

        var clientId = await EnsureClient(user, req, ct);
        var siteStart = StudioTime.ToSite(start, facts.Zone);
        var siteEnd = StudioTime.ToSite(end, facts.Zone);
        var staffId = chosen.Staff!.Id!.Value;
        return await ClaimedBooking(user, clientId, StudioBooking.APPOINTMENT,
            $"appt:{user}:{type.Id}:{start.UtcDateTime:yyyyMMddTHHmmssZ}", 0, siteStart, siteEnd, facts,
            call: async c =>
            {
                var r = await _mb.Write("AddAppointment", token => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = req.LocationId.Value,
                        SessionTypeId = type.Id,
                        StaffId = staffId,
                        StartDateTime = StudioTime.ToWire(start, facts.Zone),
                        EndDateTime = StudioTime.ToWire(end, facts.Zone),
                        StaffRequested = req.StaffId.HasValue,
                        SendEmail = false,
                    },
                }, cancellationToken: c), c);
                return r.Appointment?.Id;
            },
            reread: c => FindAppointment(clientId, type.Id!.Value, start, facts, c),
            ct);
    }

    /// <summary>claim -> Mindbody call -> record the result on the claim; a second caller waits and gets the same answer.</summary>
    private async Task<(StudioBookingDto, bool)> ClaimedBooking(string user, string clientId, string kind, string key, int classId,
        DateTimeOffset start, DateTimeOffset end, SiteFacts facts,
        Func<CancellationToken, Task<long?>> call, Func<CancellationToken, Task<long?>> reread, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + Budget;
        while (true)
        {
            var claim = new StudioBookingClaim { Key = key, Kind = kind, StartUtc = start.ToUniversalTime(), EndUtc = end.ToUniversalTime() };
            _db.StudioBookingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);   // the claim: the primary key refuses a second one
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)   // ArgumentException: the in-memory store
            {
                _db.ChangeTracker.Clear();
                var settled = await AwaitClaim(key, deadline, async c =>
                {
                    // A claim nobody settled for minutes: settle it by re-reading the studio before anyone retries.
                    var found = await Settled(reread);
                    if (found == null) return false;
                    await Record(user, clientId, kind, key, classId, found.Value);
                    return true;
                }, ct);
                if (settled != null) return (ToBooking(settled, facts), false);
                continue;   // the first one was refused and released: take the claim
            }
            _db.ChangeTracker.Clear();

            long? id = null;
            try
            {
                id = await call(ct);
                if (id == null) throw new StudioException(503, "The studio did not confirm the booking.");
            }
            catch (UnknownOutcomeException)
            {
                // Settle here, in the write's own catch: re-read by what we sent. If the re-read fails too the
                // claim stays Pending (the outcome is unknown, not failed) and the answer says "in progress".
                id = await Settled(reread);
                if (id == null)
                {
                    await ReleaseClaim(key);
                    throw new StudioException(503, "The studio system did not answer and no booking was made; please try again.");
                }
            }
            catch (StudioException ex) when (ex.Status is >= 400 and < 500 && ex.Status is not (404 or 401 or 403))
            {
                // The provider may refuse because the booking already exists: re-read and carry on with what is there.
                try { id = await Settled(reread); } catch (StudioException) { id = null; }
                if (id == null) { await ReleaseClaim(key); throw; }
            }
            catch (Exception ex) when (!(ex is StudioException { Status: 409 }))
            {
                await ReleaseClaim(key);
                throw;
            }

            await Record(user, clientId, kind, key, classId, id.Value);
            _logger.LogInformation("Studio {Kind} booking {Id} recorded for {User}", kind, id, user);
            var done = await _db.StudioBookingClaims.AsNoTracking().FirstAsync(c => c.Key == key, CancellationToken.None);
            return (ToBooking(done, facts), true);
        }
    }

    private async Task Record(string user, string clientId, string kind, string key, int classId, long id)
    {
        await UpdateWhere(_db.StudioBookingClaims.Where(c => c.Key == key), c => { c.State = StudioBookingClaim.BOOKED; c.MindbodyId = id; });
        var existing = await _db.StudioBookings.FindAsync([kind, id], CancellationToken.None);
        if (existing == null)
        {
            _db.StudioBookings.Add(new StudioBooking { Kind = kind, MindbodyId = id, Owner = user, MindbodyClientId = clientId, ClassId = classId });
            try { await _db.SaveChangesAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException) { _db.ChangeTracker.Clear(); }
        }
        else if (existing.Cancelled)
        {
            existing.Cancelled = false;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        _db.ChangeTracker.Clear();
    }

    private Task ReleaseClaim(string key)
        => DeleteWhere(_db.StudioBookingClaims.Where(c => c.Key == key && c.State == StudioBookingClaim.PENDING));

    /// <summary>Waits for the first claim to settle; null means it was released (the caller takes the claim).</summary>
    private async Task<StudioBookingClaim?> AwaitClaim(string key, DateTimeOffset deadline, Func<CancellationToken, Task<bool>> settleStale, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (row == null) return null;
            if (row.State == StudioBookingClaim.BOOKED && row.MindbodyId.HasValue) return row;
            if (DateTimeOffset.UtcNow - row.CreatedUtc > StaleClaim)
            {
                if (await settleStale(ct)) continue;      // it had booked after all: answer with it
                await ReleaseClaim(key);                   // it had not: drop the stale claim so a caller can take it
                return null;
            }
            if (DateTimeOffset.UtcNow >= deadline)
                throw new StudioException(409, "This booking is already in progress; it will complete shortly.");
            await Task.Delay(PollInterval, ct);
        }
    }

    private static StudioBookingDto ToBooking(StudioBookingClaim c, SiteFacts facts)
        => new(c.MindbodyId!.Value, c.Kind, StudioTime.ToSite(c.StartUtc!.Value, facts.Zone), StudioTime.ToSite(c.EndUtc!.Value, facts.Zone), "booked");

    // ---- re-reads -----------------------------------------------------------------------------

    /// <summary>A re-read: bounded on its own (the request budget may be spent) and never reports "not found" for "could not read".</summary>
    private static async Task<T> Settled<T>(Func<CancellationToken, Task<T>> read)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { return await read(cts.Token); }
        catch (OperationCanceledException) { throw new StudioException(409, "The outcome is still being confirmed with the studio; try again shortly."); }
    }

    private async Task<long?> FindClassVisit(string clientId, int classId, DateTimeOffset start, SiteFacts facts, CancellationToken ct)
    {
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, facts.Zone).DateTime);
            var visits = await _mb.Walk<Visit>("GetClientVisits", async (token, limit, offset) =>
            {
                var r = await _mb.Client.ClientApi.GetClientVisits(new ClientRequests.GetClientVisitsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = StudioTime.DateOnWire(day.AddDays(-1)),
                    RequestEndDate = StudioTime.DateOnWire(day.AddDays(1)),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return (r.Visits, r.PaginationResponse?.TotalResults);
            }, ct);
            if (visits.Truncated) throw new StudioException(409, "The outcome is still being confirmed with the studio; try again shortly.");
            return visits.Items.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id.HasValue)?.Id;
        }
    }

    private async Task<long?> FindAppointment(string clientId, int sessionTypeId, DateTimeOffset start, SiteFacts facts, CancellationToken ct)
    {
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, facts.Zone).DateTime);
            var found = await _mb.Walk<Appointment>("GetStaffAppointments", async (token, limit, offset) =>
            {
                var r = await _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = StudioTime.DateOnWire(day),
                    RequestEndDate = StudioTime.DateOnWire(day),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            }, ct);
            if (found.Truncated) throw new StudioException(409, "The outcome is still being confirmed with the studio; try again shortly.");
            return found.Items.FirstOrDefault(a => a.Id.HasValue && a.SessionTypeId == sessionTypeId && a.StartDateTime.HasValue
                && !IsCancelled(a)
                && Math.Abs((StudioTime.Instant(a.StartDateTime.Value, facts.Zone) - start).TotalMinutes) < 1)?.Id;
        }
    }

    private static bool IsCancelled(Appointment a)
        => a.Status != null && (a.Status.Equals(MindbodyPublicApi.Models.Enums.Status.Cancelled) || a.Status.Equals(MindbodyPublicApi.Models.Enums.Status.LateCancelled));

    // =========================================================================================
    // F4 cancel
    // =========================================================================================

    public async Task CancelBooking(string user, string kind, long bookingId, CancellationToken ct)
    {
        var booking = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.MindbodyId == bookingId && b.Owner == user, ct);
        // Unknown and somebody else's look the same.
        if (booking == null) throw new StudioException(404, "There is no such booking of yours.");
        if (booking.Cancelled) return;   // a repeated cancel is a success
        var facts = await _mb.GetFacts(ct);

        if (kind == StudioBooking.CLASS)
        {
            try
            {
                await _mb.Write("RemoveClientFromClass", token => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest { ClientId = booking.MindbodyClientId, ClassId = booking.ClassId, SendEmail = false },
                }, cancellationToken: ct), ct);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException || ex is StudioException { Status: >= 400 and < 500 })
            {
                // Settle by re-reading: gone means done.
                var claim = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.MindbodyId == bookingId, CancellationToken.None);
                var start = claim?.StartUtc ?? DateTimeOffset.UtcNow;
                var stillThere = await Settled(c => FindClassVisit(booking.MindbodyClientId, booking.ClassId, start, facts, c));
                if (stillThere != null)
                {
                    if (ex is StudioException se) throw se;
                    throw new StudioException(503, "The studio system did not answer; the booking is still in place, please try again.");
                }
            }
        }
        else
        {
            try
            {
                await _mb.Write("UpdateAppointment", token => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, cancellationToken: ct), ct);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException || ex is StudioException { Status: >= 400 and < 500 })
            {
                var cl = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.MindbodyId == bookingId, CancellationToken.None);
                var current = await Settled(c => ReadAppointment(bookingId, booking.MindbodyClientId, cl?.StartUtc ?? DateTimeOffset.UtcNow, facts, c));
                if (current != null && !IsCancelled(current))
                {
                    if (ex is StudioException se) throw se;
                    throw new StudioException(503, "The studio system did not answer; the booking is still in place, please try again.");
                }
            }
        }

        _db.ChangeTracker.Clear();
        await UpdateWhere(_db.StudioBookings.Where(b => b.Kind == kind && b.MindbodyId == bookingId), b => b.Cancelled = true);
        // The claim goes, so the shopper can book again.
        await DeleteWhere(_db.StudioBookingClaims.Where(c => c.Kind == kind && c.MindbodyId == bookingId));
        _logger.LogInformation("Studio {Kind} booking {Id} cancelled by {User}", kind, bookingId, user);
    }

    private async Task<Appointment?> ReadAppointment(long id, string clientId, DateTimeOffset around, SiteFacts facts, CancellationToken ct)
    {
        // Mindbody finds an appointment by id only together with a date window, so search the days around it.
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(around, facts.Zone).DateTime);
        var found = await _mb.Walk<Appointment>("GetStaffAppointments", async (token, limit, offset) =>
        {
            var r = await _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.DateOnWire(day.AddDays(-1)),
                RequestEndDate = StudioTime.DateOnWire(day.AddDays(1)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        if (found.Truncated) throw new StudioException(409, "The outcome is still being confirmed with the studio; try again shortly.");
        return found.Items.FirstOrDefault(a => a.Id == id);
    }

    // =========================================================================================
    // F5 trainers
    // =========================================================================================

    public async Task<StudioTrainerListResponse> ListTrainers(CancellationToken ct)
    {
        var (staff, truncated, _) = await _mb.Walk<Staff>("GetStaff", async (token, limit, offset) =>
        {
            var r = await _mb.Client.StaffApi.GetStaff(new StaffRequests.GetStaffOperationRequest
            { SiteId = _mb.SiteId, Authorization = token, RequestIncludeInactive = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);
        // Without the permission to view staff details Mindbody silently hides them: refuse rather than return masked data.
        if (staff.Count > 0 && staff.All(s => s.Email == null && s.HomePhone == null && s.MobilePhone == null && s.WorkPhone == null && s.Address == null))
            throw new StudioException(424, "The studio login used by this app is not allowed to view trainer contact details.");
        return new StudioTrainerListResponse(staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Active, s.Bio,
            s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country)).ToList(), truncated);
    }
}
