using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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

/// <summary>Studio bookings: reads from Mindbody, find-or-create of the studio client, bookings and cancels.</summary>
public sealed class StudioService
{
    public const int MaxRangeDays = 31;
    private const int ClassHorizonDays = 180;
    private const int ClassPageCeiling = 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    /// <summary>A claim older than this (longer than the longest write budget) was abandoned by a dead process.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    private readonly MindbodyGateway _mb;
    private readonly StudioReferenceData _ref;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioReferenceData reference, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _ref = reference;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- time helpers

    /// <summary>Mindbody sends site wall-clock times without an offset; the SDK reads the wall clock, we attach the site's offset.</summary>
    private static DateTimeOffset? Site(DateTimeOffset? wire, TimeZoneInfo zone) =>
        wire is null ? null : SiteLocal(wire.Value.DateTime, zone);

    private static DateTimeOffset SiteLocal(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateOnly TodayAt(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    private static string Norm(string userName) => userName.Trim().ToUpperInvariant();

    // ---------------------------------------------------------------- 1. classes

    public async Task<StudioClassListResponse> ListClasses(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _ref.GetSiteZone(ct);
        var start = from ?? TodayAt(zone);
        var end = to ?? start.AddDays(7);
        ValidateRange(start, end);

        var (items, complete) = await ReadClasses(zone, start, end, null, null, ct);
        var now = DateTimeOffset.UtcNow;
        var result = new List<StudioClassDto>();
        foreach (var c in items)
        {
            var s = Site(c.StartDateTime, zone);
            var e = Site(c.EndDateTime, zone);
            if (c.Id is null || s is null || e is null) continue;
            if (!CanAttend(c, s.Value, zone, now)) continue;
            var sd = DateOnly.FromDateTime(s.Value.DateTime);
            if (sd < start || sd > end) continue;
            result.Add(new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, c.ClassDescription?.Description, s.Value, e.Value,
                c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name,
                Math.Max(0, Math.Min((c.WebCapacity ?? 0) - (c.WebBooked ?? 0), (c.MaxCapacity ?? 0) - (c.TotalBooked ?? 0)))));
        }
        return new StudioClassListResponse(result.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList(), complete);
    }

    /// <summary>A class a shopper can attend: on, not started, open to web booking, with room, inside its booking window.</summary>
    private static bool CanAttend(Class c, DateTimeOffset start, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (start <= now) return false;
        if ((c.WebCapacity ?? 0) <= 0 || (c.WebBooked ?? 0) >= c.WebCapacity) return false;
        if (c.MaxCapacity is not null && (c.TotalBooked ?? 0) >= c.MaxCapacity) return false;
        var w = c.BookingWindow;
        if (w?.StartDateTime is not null && Site(w.StartDateTime, zone) > now) return false;
        if (w?.EndDateTime is not null && Site(w.EndDateTime, zone) < now) return false;
        return true;
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");
    }

    private async Task<(List<Class> Items, bool Complete)> ReadClasses(TimeZoneInfo zone, DateOnly from, DateOnly to,
        IReadOnlyList<int>? ids, string? token, CancellationToken ct)
    {
        var rangeStart = SiteLocal(from.ToDateTime(TimeOnly.MinValue), zone);
        var rangeEnd = SiteLocal(to.ToDateTime(new TimeOnly(23, 59, 59)), zone);
        return await StudioReferenceData.Walk<Class>(async (limit, offset) =>
        {
            var request = new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                RequestStartDateTime = rangeStart,
                RequestEndDateTime = rangeEnd,
                RequestClassIds = ids,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            };
            // The SDK always sends the Authorization header (an empty one is an invalid header value), so the staff
            // token is used; what a shopper sees is built field by field and never includes other clients' data.
            var r = await _mb.Staff((tok, t) => _mb.Client.ClassApi.GetClasses(request with { Authorization = tok }, cancellationToken: t), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ClassPageCeiling, ct);
    }

    // ---------------------------------------------------------------- 2. session times

    public async Task<StudioSlotListResponse> ListSlots(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ValidateRange(from, to);
        var type = await RequireAppointmentType(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength!.Value);
        var zone = await _ref.GetSiteZone(ct);

        var times = await ReadSessionTimes(sessionTypeId, ct);
        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(t));
                if (zone.IsInvalidTime(wall)) continue;
                var start = SiteLocal(wall, zone);
                slots.Add(new StudioSlotDto(start, start + length));
            }
        }
        return new StudioSlotListResponse(sessionTypeId, slots.OrderBy(s => s.StartTime).ToList(), true);
    }

    private async Task<SessionType> RequireAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var types = await _ref.GetSessionTypes(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null || type.Type != MindbodyPublicApi.Models.Enums.Type1.Appointment || type.DefaultTimeLength is not > 0)
            throw new StudioException(400, $"Session type {sessionTypeId} is not a one-to-one session the studio offers online.");
        return type;
    }

    private async Task<List<TimeSpan>> ReadSessionTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.Staff((tok, t) => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: t), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var result = new List<TimeSpan>();
        foreach (var s in raw ?? [])
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) result.Add(new TimeSpan(ts.Hours, ts.Minutes, ts.Seconds));
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, out var dto)) result.Add(dto.DateTime.TimeOfDay);
            else _logger.LogWarning("Skipping an unreadable session time from the studio system.");
        }
        return result.Distinct().OrderBy(x => x).ToList();
    }

    // ---------------------------------------------------------------- studio client (find-or-create)

    private async Task<string> EnsureClient(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var key = Norm(userName);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == key, ct);
            if (row is { Status: StudioClient.Created }) return row.MindbodyClientId;
            if (row is not null)
            {
                if (DateTime.UtcNow - row.CreatedUtc > StaleAfter) await SettleStaleClient(row);
                else await Wait(ct);
                continue;
            }

            // First booking: validate everything the studio needs BEFORE the claim is taken.
            var fill = await ValidateDetails(details, ct);
            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? (userName.Contains('@') ? userName : null);

            var claim = new StudioClient
            {
                UserName = key,
                MindbodyClientId = "esw" + Guid.NewGuid().ToString("N")[..16],
                HomeLocationId = fill.HomeLocationId,
                Status = StudioClient.Pending,
                CreatedUtc = DateTime.UtcNow,
            };
            if (!await TryInsert(claim, ct)) continue;   // another request took it: wait for its result

            var d = details!;
            try
            {
                var response = await _mb.Staff((tok, t) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new AddClientRequest
                    {
                        FirstName = d.FirstName!.Trim(),
                        LastName = d.LastName!.Trim(),
                        NewId = claim.MindbodyClientId,
                        Email = email,
                        AddressLine1 = d.AddressLine1!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = fill.Referral,
                        HomeLocation = new Location { Id = fill.HomeLocationId },
                        // The studio system reads dates as wall-clock values and misreads an offset, so the
                        // date of birth is sent as a plain local date-time, not as a DateTimeOffset.
                        AdditionalProperties = { ["BirthDate"] = JsonSerializer.SerializeToElement(
                            d.BirthDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00") },
                    },
                }, cancellationToken: t), ct, write: true);
                var id = response.Client?.Id ?? claim.MindbodyClientId;
                await MarkClientCreated(key, id);
                return id;
            }
            catch (StudioException ex)
            {
                // The create may have lost a race, been refused because the client exists, or have an unknown outcome.
                // Re-read by the reference we sent and carry on with what the studio system holds.
                string? existing = null;
                var reread = false;
                try
                {
                    existing = await FindClientId(claim.MindbodyClientId, CancellationToken.None);
                    reread = true;
                }
                catch (StudioException)
                {
                }
                if (existing is null && reread && ex.Failure == StudioFailure.Rejected && email is not null)
                {
                    // The studio already holds a client for this person that this app has no record of (for example a
                    // client created before the link was stored). Adopt it only when e-mail AND name both match.
                    try { existing = await FindClientByIdentity(email, d.FirstName!, d.LastName!, CancellationToken.None); }
                    catch (StudioException) { }
                }
                if (existing is not null)
                {
                    await MarkClientCreated(key, existing);
                    return existing;
                }
                if (reread || ex.Failure != StudioFailure.Unknown) await Release(claim);
                throw;
            }
        }
    }

    private async Task<string?> FindClientId(string newId, CancellationToken ct)
    {
        var r = await _mb.Staff((tok, t) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestClientIDs = [newId],
            RequestIncludeInactive = true,
        }, cancellationToken: t), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string?> FindClientByIdentity(string email, string first, string last, CancellationToken ct)
    {
        var r = await _mb.Staff((tok, t) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestSearchText = email,
            RequestIncludeInactive = true,
            RequestLimit = 100,
        }, cancellationToken: t), ct);
        var matches = (r.Clients ?? []).Where(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.FirstName?.Trim(), first.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.LastName?.Trim(), last.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0].Id : null;
    }

    private async Task SettleStaleClient(StudioClient row)
    {
        var id = await FindClientId(row.MindbodyClientId, CancellationToken.None);
        if (id is not null) await MarkClientCreated(row.UserName, id);
        else await Release(row);
    }

    private async Task MarkClientCreated(string key, string id)
    {
        var tracked = await _db.StudioClients.FirstAsync(c => c.UserName == key);
        tracked.MindbodyClientId = id;
        tracked.Status = StudioClient.Created;
        await _db.SaveChangesAsync();
    }

    private sealed record Validated(int HomeLocationId, string Referral);

    private async Task<Validated> ValidateDetails(StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        if (d is null) missing.AddRange(["homeLocationId", "firstName", "lastName", "addressLine1", "city", "state", "postalCode", "birthDate", "mobilePhone", "referral"]);
        else
        {
            if (d.HomeLocationId is null) missing.Add("homeLocationId");
            Need(d.FirstName, "firstName");
            Need(d.LastName, "lastName");
            Need(d.AddressLine1, "addressLine1");
            Need(d.City, "city");
            Need(d.State, "state");
            Need(d.PostalCode, "postalCode");
            if (d.BirthDate is null) missing.Add("birthDate");
            Need(d.MobilePhone, "mobilePhone");
            Need(d.Referral, "referral");
        }
        if (missing.Count > 0)
            throw new StudioException(400, "This is your first booking, so the studio needs your details. Missing: " + string.Join(", ", missing) + ".");

        d = d!;
        var zone = await _ref.GetSiteZone(ct);
        var today = TodayAt(zone);
        if (d.BirthDate > today || d.BirthDate < new DateOnly(1900, 1, 1))
            throw new StudioException(400, "birthDate is not a valid date of birth.");

        var locations = await _ref.GetLocations(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _ref.GetReferralTypes(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.Referral!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "referral must be one of: " + string.Join(", ", referrals) + ".");

        var supported = new[] { "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation" };
        var unsupported = (await _ref.GetRequiredClientFields(ct)).Where(f => !supported.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(400, "The studio also requires details this app cannot collect: " + string.Join(", ", unsupported) + ".");
        return new Validated(d.HomeLocationId!.Value, referral);
    }

    // ---------------------------------------------------------------- 3. bookings

    public async Task<StudioBookingResponse> BookClass(string userName, ClassBookingRequest request, CancellationToken ct)
    {
        var zone = await _ref.GetSiteZone(ct);
        // The same request again (a retry) gets the first one's booking, before any "is it still free" check.
        var already = await ExistingBooking(Norm(userName), StudioBooking.KindClass, request.ClassId.ToString(CultureInfo.InvariantCulture), ct);
        if (already is not null) return ToResponse(already);
        var cls = await FindClass(request.ClassId, zone, null, ct);
        if (!CanAttend(cls, Site(cls.StartDateTime, zone)!.Value, zone, DateTimeOffset.UtcNow))
            throw new StudioException(409, "This class cannot be booked: it is cancelled, full, closed for booking or already started.");
        var clientId = await EnsureClient(userName, request.Client, ct);
        return await BookClassCore(Norm(userName), clientId, cls, zone, ct);
    }

    public async Task<StudioBookingResponse> BookClassForShopper(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw new StudioException(400, "shopper is required.");
        var user = await _users.FindByNameAsync(request.Shopper.Trim());
        if (user?.UserName is null) throw new StudioException(404, $"Shopper '{request.Shopper}' does not exist.");
        var key = Norm(user.UserName);
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == key, ct);
        if (client is not { Status: StudioClient.Created })
            throw new StudioException(409, "This shopper is not a studio client yet; they must make their first booking themselves.");
        var zone = await _ref.GetSiteZone(ct);
        var cls = await FindClass(request.ClassId, zone, "staff", ct);
        return await BookClassCore(key, client.MindbodyClientId, cls, zone, ct);
    }

    private async Task<Class> FindClass(int classId, TimeZoneInfo zone, string? staff, CancellationToken ct)
    {
        var today = TodayAt(zone);
        var (items, _) = await ReadClasses(zone, today, today.AddDays(ClassHorizonDays), [classId], staff, ct);
        var cls = items.FirstOrDefault(c => c.Id == classId);
        if (cls is null || Site(cls.StartDateTime, zone) is null)
            throw new StudioException(404, $"Class {classId} was not found in the studio's timetable.");
        if (staff is not null && (cls.IsCanceled == true || Site(cls.EndDateTime, zone) < DateTimeOffset.UtcNow))
            throw new StudioException(409, "This class is cancelled or already over.");
        return cls;
    }

    private async Task<StudioBookingResponse> BookClassCore(string key, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = Site(cls.StartDateTime, zone);
        var end = Site(cls.EndDateTime, zone);
        var row = await BookCore(key, StudioBooking.KindClass, cls.Id!.Value.ToString(CultureInfo.InvariantCulture),
            r =>
            {
                r.MindbodyClientId = clientId;
                r.ClassId = cls.Id;
                r.StartTime = start;
                r.EndTime = end;
            },
            async (r, t) =>
            {
                var response = await _mb.Staff((tok, c) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = cls.Id.Value, SendEmail = false },
                }, cancellationToken: c), t, write: true);
                if (response.Visit?.Id is null)
                    throw new StudioException(409, "The class is full; the shopper was not booked.");
                return response.Visit.Id;
            },
            async (r, t) =>
            {
                var visit = await FindVisit(clientId, cls.Id.Value, start, zone, t);
                return visit?.Id;
            }, ct);
        return ToResponse(row);
    }

    public async Task<StudioBookingResponse> BookAppointment(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        var zone = await _ref.GetSiteZone(ct);
        var type = await RequireAppointmentType(request.SessionTypeId, ct);
        var locations = await _ref.GetLocations(ct);
        if (!locations.Any(l => l.Id == request.LocationId))
            throw new StudioException(400, $"locationId {request.LocationId} is not one of the studio's locations.");

        var start = TimeZoneInfo.ConvertTime(request.StartTime, zone);
        var key = Norm(userName);
        var resource = $"{request.SessionTypeId}|{request.StaffId}|{start.UtcDateTime:yyyyMMddTHHmm}";
        var already = await ExistingBooking(key, StudioBooking.KindAppointment, resource, ct);
        if (already is not null) return ToResponse(already);

        if (start <= DateTimeOffset.UtcNow) throw new StudioException(400, "startTime must be in the future.");
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength!.Value);
        await RequireFreeStart(request, type, start, zone, ct);

        var clientId = await EnsureClient(userName, request.Client, ct);
        var end = start + length;
        var row = await BookCore(key, StudioBooking.KindAppointment, resource,
            r =>
            {
                r.MindbodyClientId = clientId;
                r.StaffId = request.StaffId;
                r.StartTime = start;
                r.EndTime = end;
                r.PartnerExternalId = "esw" + Guid.NewGuid().ToString("N");
            },
            async (r, t) =>
            {
                var response = await _mb.Staff((tok, c) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = request.LocationId,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = request.StaffId,
                        PartnerExternalId = r.PartnerExternalId,
                        SendEmail = false,
                        // Wall-clock in the studio's time zone, without an offset: the studio system rejects an offset.
                        AdditionalProperties = { ["StartDateTime"] = JsonSerializer.SerializeToElement(
                            start.DateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)) },
                    },
                }, cancellationToken: c), t, write: true);
                if (response.Appointment?.Id is null)
                    throw new StudioException(502, "The studio system did not confirm the appointment.", StudioFailure.Unknown);
                return response.Appointment.Id;
            },
            async (r, t) => (await FindAppointment(clientId, request.StaffId, start, r.PartnerExternalId, zone, t))?.Id, ct);
        return ToResponse(row);
    }

    /// <summary>The (trainer, start) must be a start a free trainer can take, on the studio's session grid.</summary>
    private async Task RequireFreeStart(AppointmentBookingRequest request, SessionType type, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var grid = await ReadSessionTimes(request.SessionTypeId, ct);
        if (!grid.Contains(new TimeSpan(start.Hour, start.Minute, 0)))
            throw new StudioException(400, "startTime is not one of the studio's session start times.");

        var day = SiteLocal(start.Date, zone);
        var (items, _) = await StudioReferenceData.Walk<Availability>(async (limit, offset) =>
        {
            var r = await _mb.Staff((tok, t) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestLocationIds = [request.LocationId],
                RequestStaffIds = [request.StaffId],
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, 5, ct);
        var wall = start.DateTime;
        var free = items.Any(a => a.Staff?.Id == request.StaffId && a.StartDateTime is not null &&
            a.StartDateTime.Value.DateTime <= wall &&
            wall <= (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime);
        if (!free)
            throw new StudioException(409, "That trainer is not free to take this session at that time.");
    }

    /// <summary>The booking this same request already made (waiting for it if it is still in flight), or null.</summary>
    private async Task<StudioBooking?> ExistingBooking(string user, string kind, string resource, CancellationToken ct)
    {
        while (true)
        {
            var last = await _db.StudioBookings.AsNoTracking()
                .Where(b => b.ShopperUserName == user && b.Kind == kind && b.ResourceKey == resource)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (last is { Status: StudioBooking.Booked }) return last;
            if (last is { Status: StudioBooking.Pending } && DateTime.UtcNow - last.CreatedUtc <= StaleAfter)
            {
                await Wait(ct);
                continue;
            }
            return null;
        }
    }

    /// <summary>Generic claim → studio call → record: the same booking requested twice gets the first one's result.</summary>
    private async Task<StudioBooking> BookCore(string user, string kind, string resource, Action<StudioBooking> init,
        Func<StudioBooking, CancellationToken, Task<long?>> perform,
        Func<StudioBooking, CancellationToken, Task<long?>> reconcile, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var last = await _db.StudioBookings.AsNoTracking()
                .Where(b => b.ShopperUserName == user && b.Kind == kind && b.ResourceKey == resource)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (last is { Status: StudioBooking.Booked }) return last;
            if (last is { Status: StudioBooking.Pending })
            {
                if (DateTime.UtcNow - last.CreatedUtc > StaleAfter) await SettleStaleBooking(last, reconcile);
                else await Wait(ct);
                continue;
            }

            var claim = new StudioBooking
            {
                ShopperUserName = user,
                Kind = kind,
                ResourceKey = resource,
                Generation = last is null ? 0 : last.Generation + 1,
                Status = StudioBooking.Pending,
                PartnerExternalId = "",
                CreatedUtc = DateTime.UtcNow,
            };
            init(claim);
            if (!await TryInsert(claim, ct)) continue;   // lost the race: wait for the winner's result

            try
            {
                claim.ProviderBookingId = await perform(claim, ct);
                claim.Status = StudioBooking.Booked;
                await _db.SaveChangesAsync();
                return claim;
            }
            catch (StudioException ex) when (ex.Failure == StudioFailure.Unknown)
            {
                // The write may have landed: look it up by what it carried before answering.
                long? found;
                try { found = await reconcile(claim, CancellationToken.None); }
                catch (StudioException) { throw; }   // still unknown: the Pending claim is settled later
                if (found is null) { await Release(claim); throw; }
                claim.ProviderBookingId = found;
                claim.Status = StudioBooking.Booked;
                await _db.SaveChangesAsync();
                return claim;
            }
            catch (StudioException)
            {
                await Release(claim);   // refused: free the claim so a corrected retry can proceed
                throw;
            }
        }
    }

    private async Task SettleStaleBooking(StudioBooking stale, Func<StudioBooking, CancellationToken, Task<long?>> reconcile)
    {
        var found = await reconcile(stale, CancellationToken.None);
        try
        {
            var tracked = await _db.StudioBookings.FindAsync(stale.ShopperUserName, stale.Kind, stale.ResourceKey, stale.Generation);
            if (tracked is null) return;
            if (found is not null)
            {
                tracked.ProviderBookingId = found;
                tracked.Status = StudioBooking.Booked;
            }
            else _db.StudioBookings.Remove(tracked);
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<VisitWithWaitlistInfo?> FindVisit(string clientId, int classId, DateTimeOffset? start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = start ?? DateTimeOffset.UtcNow;
        var (visits, _) = await StudioReferenceData.Walk<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await _mb.Staff((tok, t) => _mb.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = SiteLocal(day.DateTime.Date.AddDays(-1), zone),
                RequestEndDate = SiteLocal(day.DateTime.Date.AddDays(1), zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, 5, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
    }

    private async Task<Appointment?> FindAppointment(string clientId, long staffId, DateTimeOffset start, string partnerId,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var (items, _) = await StudioReferenceData.Walk<Appointment>(async (limit, offset) =>
        {
            var r = await _mb.Staff((tok, t) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStaffIds = [staffId],
                RequestStartDate = SiteLocal(start.DateTime.Date, zone),
                RequestEndDate = SiteLocal(start.DateTime.Date, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, 5, ct);
        var live = items.Where(a => a.Status != MindbodyPublicApi.Models.Enums.Status.Cancelled &&
                                    a.Status != MindbodyPublicApi.Models.Enums.Status.LateCancelled).ToList();
        return live.FirstOrDefault(a => a.PartnerExternalId == partnerId)
            ?? live.FirstOrDefault(a => a.StartDateTime?.DateTime == start.DateTime && a.StaffId == staffId);
    }

    private static StudioBookingResponse ToResponse(StudioBooking b) =>
        new(b.ProviderBookingId ?? 0, b.Kind, b.Status == StudioBooking.Booked ? "booked" : b.Status.ToLowerInvariant(),
            b.StartTime, b.EndTime, b.ClassId, b.StaffId);

    // ---------------------------------------------------------------- 4. cancel

    public async Task CancelBooking(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var user = Norm(userName);
        var booking = await _db.StudioBookings.AsNoTracking()
            .Where(b => b.ShopperUserName == user && b.Kind == kind && b.ProviderBookingId == bookingId &&
                        (b.Status == StudioBooking.Booked || b.Status == StudioBooking.Cancelled))
            .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
        // Another shopper's booking looks exactly like one that does not exist.
        if (booking is null) throw new StudioException(404, "Booking not found.");

        var zone = await _ref.GetSiteZone(ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var cancel = await _db.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(c =>
                c.ShopperUserName == user && c.Kind == kind && c.ResourceKey == booking.ResourceKey && c.Generation == booking.Generation, ct);
            if (cancel is { Status: StudioCancellation.Cancelled } || (cancel is null && booking.Status == StudioBooking.Cancelled))
                return;   // already cancelled: the same success again
            if (cancel is not null)
            {
                if (DateTime.UtcNow - cancel.CreatedUtc > StaleAfter) await SettleStaleCancel(cancel, booking, zone);
                else await Wait(ct);
                continue;
            }

            var claim = new StudioCancellation
            {
                ShopperUserName = user, Kind = kind, ResourceKey = booking.ResourceKey, Generation = booking.Generation,
                Status = StudioCancellation.Pending, CreatedUtc = DateTime.UtcNow,
            };
            if (!await TryInsert(claim, ct)) continue;

            try
            {
                await PerformCancel(booking, bookingId, zone, ct);
            }
            catch (StudioException ex) when (ex.Failure == StudioFailure.Unknown)
            {
                bool cancelled;
                try { cancelled = await IsCancelled(booking, zone, CancellationToken.None); }
                catch (StudioException) { throw; }   // still unknown: settled later from the Pending claim
                if (!cancelled) { await Release(claim); throw; }
            }
            catch (StudioException)
            {
                await Release(claim);
                throw;
            }
            await MarkCancelled(claim);
            return;
        }
    }

    private async Task PerformCancel(StudioBooking b, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        if (b.Kind == StudioBooking.KindClass)
        {
            await _mb.Staff((tok, t) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = b.ClassId!.Value,
                    ClientId = b.MindbodyClientId,
                    VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                    SendEmail = false,
                },
            }, cancellationToken: t), ct, write: true);
        }
        else
        {
            await _mb.Staff((tok, t) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, cancellationToken: t), ct, write: true);
        }
    }

    private async Task<bool> IsCancelled(StudioBooking b, TimeZoneInfo zone, CancellationToken ct)
    {
        if (b.Kind == StudioBooking.KindClass)
            return await FindVisit(b.MindbodyClientId, b.ClassId!.Value, b.StartTime, zone, ct) is null;
        var r = await _mb.Staff((tok, t) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestClientId = b.MindbodyClientId,
            RequestAppointmentIds = [(int)b.ProviderBookingId!.Value],
        }, cancellationToken: t), ct);
        var a = r.Appointments?.FirstOrDefault(x => x.Id == b.ProviderBookingId);
        return a is null || a.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled ||
               a.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled;
    }

    private async Task SettleStaleCancel(StudioCancellation stale, StudioBooking booking, TimeZoneInfo zone)
    {
        var cancelled = await IsCancelled(booking, zone, CancellationToken.None);
        try
        {
            if (cancelled) await MarkCancelled(stale);
            else await Release(stale);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    private async Task MarkCancelled(StudioCancellation claim)
    {
        var c = await _db.StudioCancellations.FindAsync(claim.ShopperUserName, claim.Kind, claim.ResourceKey, claim.Generation);
        if (c is not null) c.Status = StudioCancellation.Cancelled;
        var b = await _db.StudioBookings.FindAsync(claim.ShopperUserName, claim.Kind, claim.ResourceKey, claim.Generation);
        if (b is not null) b.Status = StudioBooking.Cancelled;
        await _db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<StudioTrainerListResponse> ListTrainers(CancellationToken ct)
    {
        var (staff, complete) = await StudioReferenceData.Walk<Staff>(async (limit, offset) =>
        {
            var r = await _mb.Staff((tok, t) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, StudioReferenceData.MaxPages, ct);
        var trainers = staff
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active,
                s.AppointmentInstructor, s.ClassTeacher, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl))
            .OrderBy(s => s.DisplayName).ThenBy(s => s.Id).ToList();
        return new StudioTrainerListResponse(trainers, complete);
    }

    // ---------------------------------------------------------------- claim plumbing

    private async Task<bool> TryInsert<T>(T entity, CancellationToken ct) where T : class
    {
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // the store refused the second claim for the same thing (the InMemory store reports a duplicate key as ArgumentException)
            _db.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    private async Task Release<T>(T claim) where T : class
    {
        try
        {
            _db.Entry(claim).State = EntityState.Deleted;
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    private static async Task Wait(CancellationToken ct)
    {
        try
        {
            await Task.Delay(PollInterval, ct);
        }
        catch (OperationCanceledException)
        {
            throw new StudioException(409, "The same request is still in progress; please check again shortly.");
        }
    }
}
