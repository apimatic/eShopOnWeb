using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features. Every Mindbody value that a caller supplies is checked against the list Mindbody offers.</summary>
public sealed class StudioService
{
    public const int MaxRangeDays = 31;
    private const int PageSize = 100;
    private const int LookAheadDays = 120;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly StudioGateway _gw;
    private readonly SiteClock _clock;
    private readonly StudioClaims _claims;
    private readonly IMemoryCache _cache;
    private readonly UserManager<ApplicationUser> _users;

    public StudioService(StudioGateway gw, SiteClock clock, StudioClaims claims, IMemoryCache cache, UserManager<ApplicationUser> users)
    {
        _gw = gw;
        _clock = clock;
        _claims = claims;
        _cache = cache;
        _users = users;
    }

    // ───────────────────────────── paging ─────────────────────────────

    private static async Task<(List<T> Items, bool Truncated, int NextOffset)> PagesAsync<T>(int maxPages,
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, total) = await fetch(offset, PageSize);
            var n = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += n;
            if (n == 0 || n < PageSize && total is null || total is not null && offset >= total) return (all, false, offset);
        }
        return (all, true, offset);
    }

    /// <summary>A reference list used to validate caller input: read whole or refuse the request, never validate against a partial list.</summary>
    private async Task<List<T>> WholeListAsync<T>(string cacheKey, int maxPages, Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        if (_cache.TryGetValue(cacheKey, out List<T>? hit) && hit is not null) return hit;
        var (items, truncated, _) = await PagesAsync(maxPages, fetch);
        if (truncated) throw StudioException.Unavailable("The studio's list could not be read completely, try again later.");
        _cache.Set(cacheKey, items, ReferenceTtl);
        return items;
    }

    private Task<List<Location>> LocationsAsync(CancellationToken ct) => WholeListAsync("studio:locations", 10, (offset, limit) =>
        _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest { SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, o, ct);
            return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse?.TotalResults);
        }, ct));

    private Task<List<SessionType>> SessionTypesAsync(CancellationToken ct) => WholeListAsync("studio:sessiontypes", 10, (offset, limit) =>
        _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, o, ct);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct));

    private async Task<List<string>> ReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:referrals", out List<string>? hit) && hit is not null) return hit;
        var list = await _gw.ReadAsync(async (token, o) =>
            (await _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, o, ct)).ReferralTypes?.ToList() ?? new List<string>(), ct);
        _cache.Set("studio:referrals", list, ReferenceTtl);
        return list;
    }

    private async Task<List<string>> RequiredClientFieldsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:requiredfields", out List<string>? hit) && hit is not null) return hit;
        var list = await _gw.ReadAsync(async (token, o) =>
            (await _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, o, ct)).RequiredClientFields?.ToList() ?? new List<string>(), ct);
        _cache.Set("studio:requiredfields", list, ReferenceTtl);
        return list;
    }

    // ───────────────────────────── 1. classes ─────────────────────────────

    public async Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var now = await _clock.NowAsync(ct);
        var today = DateOnly.FromDateTime(now);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber >= MaxRangeDays) throw StudioException.BadRequest($"The range may cover at most {MaxRangeDays} days.");

        var (all, truncated, next) = await PagesAsync(20, (offset, limit) => FetchClassesAsync(start, end, offset, limit, true, null, ct));
        var classes = all
            .Where(c => IsAttendable(c, now, zone))
            .Select(c => ToClassDto(c, zone))
            .Where(c => DateOnly.FromDateTime(c.StartTime.DateTime) >= start && DateOnly.FromDateTime(c.StartTime.DateTime) <= end)
            .OrderBy(c => c.StartTime)
            .ToList();
        return new ClassListResponse(start, end, classes, truncated, truncated ? next : null);
    }

    private Task<(IReadOnlyList<Class>? Items, int? Total)> FetchClassesAsync(DateOnly from, DateOnly to, int offset, int limit, bool schedulingWindow, int? classId, CancellationToken ct) =>
        _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                // Mindbody compares only the date; the date is sent as midnight so it survives the UTC rendering.
                RequestStartDateTime = SiteClock.ForProviderDate(from),
                RequestEndDateTime = SiteClock.ForProviderDate(to),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow,
                RequestClassIds = classId is null ? null : new[] { classId.Value },
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, ct);
            return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    private static bool IsFull(Class c) =>
        c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity || c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity;

    /// <summary>A class a shopper can attend: shown to clients, not cancelled, room left, not over.</summary>
    private static bool IsAttendable(Class c, DateTime now, TimeZoneInfo zone) =>
        c.Active == true && c.IsCanceled != true && c.StartDateTime is not null && c.EndDateTime is not null
        && !IsFull(c) && c.EndDateTime.Value.DateTime > now;

    private static ClassDto ToClassDto(Class c, TimeZoneInfo zone) => new(
        c.Id ?? 0,
        c.ClassDescription?.Name,
        c.ClassDescription?.Description,
        SiteClock.FromProvider(c.StartDateTime!.Value, zone),
        SiteClock.FromProvider(c.EndDateTime!.Value, zone),
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.Name);

    // ───────────────────────────── 2. session times ─────────────────────────────

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (from is null || to is null) throw StudioException.BadRequest("'from' and 'to' dates are required.");
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber >= MaxRangeDays) throw StudioException.BadRequest($"The range may cover at most {MaxRangeDays} days.");

        var zone = await _clock.ZoneAsync(ct);
        var type = await AppointmentTypeAsync(sessionTypeId.Value, ct);
        var length = await SessionLengthAsync(type, sessionTypeId.Value, ct);
        var grid = await GridAsync(sessionTypeId.Value, ct);

        var slots = new List<SlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
            foreach (var t in grid)
            {
                var wall = day.ToDateTime(t);
                var start = SiteClock.Resolve(wall, zone, skipGap: true); // a time that does not exist on a DST day is not a slot
                if (start is null) continue;
                slots.Add(new SlotDto(start.Value, SiteClock.Resolve(wall.Add(length), zone)!.Value));
            }
        return new SlotListResponse(sessionTypeId.Value, from.Value, to.Value, slots);
    }

    private async Task<SessionType> AppointmentTypeAsync(int id, CancellationToken ct)
    {
        var type = (await SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == id);
        if (type is null) throw StudioException.NotFound("That session type does not exist.");
        if (type.Type != Type1.Appointment) throw StudioException.Unprocessable("That session type is not a one-to-one session.");
        return type;
    }

    private async Task<List<TimeOnly>> GridAsync(int sessionTypeId, CancellationToken ct)
    {
        var strings = await _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, o, ct);
            // The per-type list is complete; the merged one is paginated and not used.
            return r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        }, ct);

        var grid = new List<TimeOnly>();
        foreach (var s in strings ?? Array.Empty<string>())
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                && !(DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) && (t = TimeOnly.FromDateTime(dt.DateTime)) == t))
                throw StudioException.Unavailable("The studio returned a session time that could not be read.");
            grid.Add(t);
        }
        return grid.Distinct().OrderBy(t => t).ToList();
    }

    private async Task<TimeSpan> SessionLengthAsync(SessionType type, int id, CancellationToken ct)
    {
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is > 0) return TimeSpan.FromMinutes(minutes.Value);
        var grid = await GridAsync(id, ct);
        var step = grid.Zip(grid.Skip(1), (a, b) => b - a).Where(x => x > TimeSpan.Zero).DefaultIfEmpty(TimeSpan.Zero).Min();
        if (step > TimeSpan.Zero) return step;
        throw StudioException.Unavailable("The studio did not say how long that session lasts.");
    }

    // ───────────────────────────── client (find-or-create) ─────────────────────────────

    private static string ClientKey(string identity) => "client:" + identity.ToLowerInvariant();

    private async Task<ClientLink?> ExistingLinkAsync(string identity, CancellationToken ct)
    {
        var row = await _claims.ReadAsync(ClientKey(identity), ct);
        return row is { Status: Models_Succeeded } && row.ResultJson is not null ? JsonSerializer.Deserialize<ClientLink>(row.ResultJson, Json) : null;
    }

    private const string Models_Succeeded = Microsoft.eShopWeb.ApplicationCore.Entities.StudioClaim.Succeeded;

    /// <summary>The caller's studio client, created once from their eShop identity with the details of their first booking.</summary>
    private async Task<ClientLink> EnsureClientAsync(string identity, StudioProfile? profile, string noProfileReason, CancellationToken ct)
    {
        var link = await ExistingLinkAsync(identity, ct);
        if (link is not null) return link;

        var user = await _users.FindByNameAsync(identity);
        if (user is null || string.IsNullOrWhiteSpace(user.Email)) throw StudioException.NotFound("That shopper has no eShop account with an email address.");
        if (profile is null) throw StudioException.Unprocessable(noProfileReason);

        var details = await ValidateProfileAsync(profile, user.Email!, identity, ct);
        var reference = JsonSerializer.Serialize(new NewClientRef(details.First, details.Last, user.Email!), Json);

        var json = await _claims.RunOnceAsync(ClientKey(identity), reference, null,
            action: async c =>
            {
                var existing = await FindDuplicateAsync(details.First, details.Last, user.Email!, c);
                if (existing is not null) return JsonSerializer.Serialize(existing, Json);
                try
                {
                    var created = await _gw.WriteAsync(async (token, o) => await _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = details.First,
                            LastName = details.Last,
                            Email = user.Email,
                            AddressLine1 = profile.AddressLine1!.Trim(),
                            City = profile.City!.Trim(),
                            State = profile.State!.Trim(),
                            PostalCode = profile.PostalCode!.Trim(),
                            BirthDate = SiteClock.ForProviderDate(profile.DateOfBirth!.Value),
                            MobilePhone = profile.MobilePhone!.Trim(),
                            ReferredBy = details.Referral,
                            HomeLocation = new Location { Id = profile.HomeLocationId },
                        },
                    }, o, c), c);
                    var id = created.Client?.Id;
                    if (string.IsNullOrWhiteSpace(id)) throw StudioException.Unavailable("The studio did not return the new client.");
                    return JsonSerializer.Serialize(new ClientLink(id, created.Client?.UniqueId), Json);
                }
                catch (StudioException ex) when (ex.Status == 422)
                {
                    // The create was refused because the client exists now (another request, instance or system made it):
                    // what the caller wants exists, so re-read by the same reference and link what comes back.
                    var winner = await FindDuplicateAsync(details.First, details.Last, user.Email!, c);
                    if (winner is null) throw;
                    return JsonSerializer.Serialize(winner, Json);
                }
            },
            reconcile: ReconcileAsync,
            ct: ct);
        return JsonSerializer.Deserialize<ClientLink>(json, Json)!;
    }

    private record NewClientRef(string First, string Last, string Email);

    private async Task<ClientLink?> FindDuplicateAsync(string first, string last, string email, CancellationToken ct)
    {
        var dup = await _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                Authorization = token,
                RequestFirstName = first,
                RequestLastName = last,
                RequestEmail = email,
                RequestLimit = PageSize,
            }, o, ct);
            return r.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id)
                && string.Equals(d.FirstName, first, StringComparison.OrdinalIgnoreCase)
                && string.Equals(d.LastName, last, StringComparison.OrdinalIgnoreCase)
                && string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase));
        }, ct);
        return dup is null ? null : new ClientLink(dup.Id!, dup.UniqueId);
    }

    private record ValidProfile(string First, string Last, string Referral);

    /// <summary>Every field the studio asks of a new client, each checked against what Mindbody offers.</summary>
    private async Task<ValidProfile> ValidateProfileAsync(StudioProfile p, string email, string identity, CancellationToken ct)
    {
        var missing = new List<string>();
        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (p.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0) throw StudioException.BadRequest("A new studio client needs: " + string.Join(", ", missing) + ".");

        if (p.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)) || p.DateOfBirth.Value.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date.");

        var locations = await LocationsAsync(ct);
        if (!locations.Any(l => l.Id == p.HomeLocationId && l.HasClasses == true))
            throw StudioException.Unprocessable("homeLocationId is not one of the studio's locations.");

        var referral = (await ReferralTypesAsync(ct)).FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null) throw StudioException.Unprocessable("referredBy is not one of the ways the studio asks about.");

        // Anything else the studio's configuration makes mandatory that we do not collect is refused with its name.
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation" };
        var uncollected = (await RequiredClientFieldsAsync(ct)).Where(f => !collected.Contains(f)).ToList();
        if (uncollected.Count > 0) throw StudioException.Unprocessable("The studio also requires: " + string.Join(", ", uncollected) + ".");

        var (first, last) = (p.FirstName?.Trim(), p.LastName?.Trim());
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(last))
        {
            var parts = (email.Split('@')[0]).Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            first = string.IsNullOrEmpty(first) ? Capitalise(parts.FirstOrDefault() ?? identity) : first;
            last = string.IsNullOrEmpty(last) ? (parts.Length > 1 ? Capitalise(parts[^1]) : "Shopper") : last;
        }
        return new ValidProfile(first!, last!, referral);
    }

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    // ───────────────────────────── 3a. book a class ─────────────────────────────

    public async Task<BookingDto> BookClassAsync(string identity, int classId, StudioProfile? profile, bool admin, CancellationToken ct)
    {
        var link = await EnsureClientAsync(identity, profile,
            admin ? "That shopper is not a studio client yet; send their profile to create one."
                  : "Your first booking needs your studio profile (profile).", ct);

        var zone = await _clock.ZoneAsync(ct);
        var cls = await FindClassAsync(classId, admin, ct);
        var key = $"class:{link.ClientId}:{classId}";
        var reference = JsonSerializer.Serialize(new BookingRef(link.ClientId, classId, null), Json);

        var json = await _claims.RunOnceAsync(key, reference, StudioClaims.ReplayWindow,
            action: async c =>
            {
                var visit = await _gw.WriteAsync(async (token, o) => (await _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = link.ClientId, ClassId = classId, BookAsDropIn = true },
                }, o, c)).Visit, c);

                if (visit?.Id is null) throw StudioException.Unavailable("The studio did not confirm the booking.");
                if (visit.WaitlistEntryId is not null) throw StudioException.Unprocessable("The class is full.");
                return JsonSerializer.Serialize(new BookingDto(visit.Id.Value, "class", classId,
                    null, SiteClock.FromProvider(visit.StartDateTime ?? cls.StartDateTime!.Value, zone),
                    SiteClock.FromProvider(visit.EndDateTime ?? cls.EndDateTime!.Value, zone), cls.Location?.Id, cls.Staff?.Id), Json);
            },
            reconcile: ReconcileAsync, ct: ct);
        return JsonSerializer.Deserialize<BookingDto>(json, Json)!;
    }

    private record BookingRef(string ClientId, int? ClassId, string? Partner, int? SessionTypeId = null, string? StartWall = null);

    /// <summary>A class the studio offers: in the timetable, not cancelled, not over, with room (shoppers: also shown to clients and inside the booking window).</summary>
    private async Task<Class> FindClassAsync(int classId, bool admin, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var now = await _clock.NowAsync(ct);
        var today = DateOnly.FromDateTime(now);
        var (items, truncated, _) = await PagesAsync(3, (offset, limit) =>
            FetchClassesAsync(today, today.AddDays(LookAheadDays), offset, limit, schedulingWindow: !admin, classId, ct));
        var cls = items.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
        {
            if (truncated) throw StudioException.Unavailable("The class could not be checked, try again.");
            throw StudioException.NotFound("That class is not in the timetable.");
        }
        if (cls.IsCanceled == true) throw StudioException.Unprocessable("That class is cancelled.");
        if (!admin && cls.Active != true) throw StudioException.NotFound("That class is not open to shoppers.");
        if (cls.StartDateTime is null || cls.EndDateTime is null) throw StudioException.Unavailable("The studio did not say when that class runs.");
        if (cls.EndDateTime.Value.DateTime <= now) throw StudioException.Unprocessable("That class is over.");
        if (IsFull(cls)) throw StudioException.Unprocessable("That class is full.");
        return cls;
    }

    // ───────────────────────────── 3b. book a one-to-one session ─────────────────────────────

    public async Task<BookingDto> BookAppointmentAsync(string identity, AppointmentBookingRequest req, CancellationToken ct)
    {
        var link = await EnsureClientAsync(identity, req.Profile, "Your first booking needs your studio profile (profile).", ct);

        var zone = await _clock.ZoneAsync(ct);
        var type = await AppointmentTypeAsync(req.SessionTypeId, ct);
        var length = await SessionLengthAsync(type, req.SessionTypeId, ct);

        var wallStart = SiteClock.ToWall(req.StartTime, zone);
        var now = await _clock.NowAsync(ct);
        if (wallStart <= now) throw StudioException.Unprocessable("That time has passed.");

        // The start must be on the session type's grid and fall inside an availability a trainer is free in.
        var grid = await GridAsync(req.SessionTypeId, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(wallStart)))
            throw StudioException.Unprocessable("That is not a time this session can start.");

        var free = await FreeAvailabilityAsync(req, wallStart, length, ct);
        var staffId = free.Staff?.Id;
        var locationId = free.Location?.Id;
        if (staffId is null || locationId is null) throw StudioException.Unavailable("The studio did not say who is free then.");

        var key = $"appt:{link.ClientId}:{req.SessionTypeId}:{wallStart:yyyyMMddTHHmm}";
        var partner = "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        var reference = JsonSerializer.Serialize(new BookingRef(link.ClientId, null, partner, req.SessionTypeId, wallStart.ToString("O", CultureInfo.InvariantCulture)), Json);

        var json = await _claims.RunOnceAsync(key, reference, StudioClaims.ReplayWindow,
            action: async c =>
            {
                var appt = await _gw.WriteAsync(async (token, o) => (await _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = link.ClientId,
                        LocationId = locationId.Value,
                        SessionTypeId = req.SessionTypeId,
                        StaffId = staffId.Value,
                        StartDateTime = SiteClock.ForProvider(wallStart),
                        EndDateTime = SiteClock.ForProvider(wallStart.Add(length)),
                        PartnerExternalId = partner,
                    },
                }, o, c)).Appointment, c);

                if (appt?.Id is null) throw StudioException.Unavailable("The studio did not confirm the booking.");
                return JsonSerializer.Serialize(new BookingDto(appt.Id.Value, "appointment", null, req.SessionTypeId,
                    SiteClock.Resolve(wallStart, zone), SiteClock.Resolve(wallStart.Add(length), zone), locationId, staffId), Json);
            },
            reconcile: ReconcileAsync, ct: ct);
        return JsonSerializer.Deserialize<BookingDto>(json, Json)!;
    }

    private async Task<Availability> FreeAvailabilityAsync(AppointmentBookingRequest req, DateTime wallStart, TimeSpan length, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wallStart);
        var (items, truncated, _) = await PagesAsync(10, (offset, limit) => _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { req.SessionTypeId },
                RequestStartDate = SiteClock.ForProviderDate(day),
                RequestEndDate = SiteClock.ForProviderDate(day),
                RequestLocationIds = req.LocationId is null ? null : new[] { req.LocationId.Value },
                RequestStaffIds = req.StaffId is null ? null : new[] { req.StaffId.Value },
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, ct);
            return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct));

        var match = items.FirstOrDefault(a =>
            a.StartDateTime is not null && a.EndDateTime is not null
            && (req.StaffId is null || a.Staff?.Id == req.StaffId)
            && (req.LocationId is null || a.Location?.Id == req.LocationId)
            && a.StartDateTime.Value.DateTime <= wallStart
            && wallStart <= (a.BookableEndDateTime ?? a.EndDateTime.Value.Subtract(length)).DateTime);
        if (match is null)
        {
            if (truncated) throw StudioException.Unavailable("Availability could not be fully read, try again.");
            throw StudioException.Unprocessable("No trainer is free at that time.");
        }
        return match;
    }

    // ───────────────────────────── 4. cancel ─────────────────────────────

    public Task<CancelDto> CancelClassBookingAsync(string identity, long bookingId, CancellationToken ct) => CancelAsync(identity, bookingId, true, ct);
    public Task<CancelDto> CancelAppointmentAsync(string identity, long bookingId, CancellationToken ct) => CancelAsync(identity, bookingId, false, ct);

    private async Task<CancelDto> CancelAsync(string identity, long bookingId, bool isClass, CancellationToken ct)
    {
        var link = await ExistingLinkAsync(identity, ct) ?? throw StudioException.NotFound("You have no such booking.");
        var kind = isClass ? "cancel-class" : "cancel-appt";
        var key = $"{kind}:{link.ClientId}:{bookingId}";
        var reference = JsonSerializer.Serialize(new CancelRef(kind, link.ClientId, bookingId), Json);

        var json = await _claims.RunOnceAsync(key, reference, null,
            action: async c =>
            {
                // Ownership first: the booking must be one of THIS caller's own (it is found by their client id).
                if (isClass)
                {
                    var visit = (await OwnVisitsAsync(link.ClientId, c)).FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null)
                        ?? throw StudioException.NotFound("You have no such booking.");
                    if (!IsCancelled(visit.AppointmentStatus?.Value) && !(visit.LateCancelled ?? false))
                    {
                        if (bookingId is > int.MaxValue or < 0) throw StudioException.NotFound("You have no such booking.");
                        await _gw.WriteAsync(async (token, o) => await _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                        {
                            SiteId = _gw.SiteId,
                            Authorization = token,
                            Body = new RemoveClientFromClassRequest { ClientId = link.ClientId, ClassId = visit.ClassId!.Value, VisitId = (int)bookingId },
                        }, o, c), c);
                    }
                    await _claims.DeleteAsync($"class:{link.ClientId}:{visit.ClassId}", Microsoft.eShopWeb.ApplicationCore.Entities.StudioClaim.Succeeded, c);
                }
                else
                {
                    var appt = (await OwnAppointmentsAsync(link.ClientId, c)).FirstOrDefault(a => a.Id == bookingId)
                        ?? throw StudioException.NotFound("You have no such booking.");
                    if (!IsCancelled(appt.Status?.Value))
                    {
                        await _gw.WriteAsync(async (token, o) => await _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                        {
                            Authorization = token,
                            Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                        }, o, c), c);
                    }
                    if (appt.SessionTypeId is not null && appt.StartDateTime is not null)
                        await _claims.DeleteAsync($"appt:{link.ClientId}:{appt.SessionTypeId}:{appt.StartDateTime.Value.DateTime:yyyyMMddTHHmm}",
                            Microsoft.eShopWeb.ApplicationCore.Entities.StudioClaim.Succeeded, c);
                }
                return JsonSerializer.Serialize(new CancelDto(bookingId, "Cancelled"), Json);
            },
            reconcile: ReconcileAsync, ct: ct);
        return JsonSerializer.Deserialize<CancelDto>(json, Json)!;
    }

    private record CancelRef(string Kind, string ClientId, long BookingId);

    private static bool IsCancelled(string? status) => status is "Cancelled" or "LateCancelled";

    private async Task<List<Visit>> OwnVisitsAsync(string clientId, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(await _clock.NowAsync(ct));
        var (items, truncated, _) = await PagesAsync(10, (offset, limit) => _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.ForProviderDate(today.AddDays(-1)),
                RequestEndDate = SiteClock.ForProviderDate(today.AddDays(LookAheadDays)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, ct);
            return ((IReadOnlyList<Visit>?)r.Visits, r.PaginationResponse?.TotalResults);
        }, ct));
        if (truncated) throw StudioException.Unavailable("Your bookings could not be fully read, try again.");
        return items;
    }

    private async Task<List<Appointment>> OwnAppointmentsAsync(string clientId, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(await _clock.NowAsync(ct));
        var (items, truncated, _) = await PagesAsync(10, (offset, limit) => _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.ForProviderDate(today.AddDays(-1)),
                RequestEndDate = SiteClock.ForProviderDate(today.AddDays(LookAheadDays)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, ct);
            return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct));
        if (truncated) throw StudioException.Unavailable("Your bookings could not be fully read, try again.");
        return items.Where(a => a.ClientId == clientId).ToList();
    }

    // ───────────────────────────── 5. trainers ─────────────────────────────

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (all, truncated, next) = await PagesAsync(20, (offset, limit) => _gw.ReadAsync(async (token, o) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, ct);
            return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct));
        var trainers = all
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active, s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
        return new TrainerListResponse(trainers, truncated, truncated ? next : null);
    }

    // ───────────────────────────── reconcile (unknown outcomes) ─────────────────────────────

    /// <summary>Re-read Mindbody for a claim's stored reference. Returns the settled result JSON, or null when the write did not happen.</summary>
    public async Task<string?> ReconcileAsync(string referenceJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(referenceJson);
        var root = doc.RootElement;
        string Str(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;

        if (root.TryGetProperty("kind", out _))
        {
            var cancel = JsonSerializer.Deserialize<CancelRef>(referenceJson, Json)!;
            if (cancel.Kind == "cancel-class")
            {
                var v = (await OwnVisitsAsync(cancel.ClientId, ct)).FirstOrDefault(x => x.Id == cancel.BookingId);
                // Gone or marked cancelled = done; still booked = the cancel did not happen.
                return v is null || IsCancelled(v.AppointmentStatus?.Value) || v.LateCancelled == true
                    ? JsonSerializer.Serialize(new CancelDto(cancel.BookingId, "Cancelled"), Json) : null;
            }
            var a = (await OwnAppointmentsAsync(cancel.ClientId, ct)).FirstOrDefault(x => x.Id == cancel.BookingId);
            return a is null || IsCancelled(a.Status?.Value) ? JsonSerializer.Serialize(new CancelDto(cancel.BookingId, "Cancelled"), Json) : null;
        }

        if (root.TryGetProperty("first", out _))
        {
            var found = await FindDuplicateAsync(Str("first"), Str("last"), Str("email"), ct);
            return found is null ? null : JsonSerializer.Serialize(found, Json);
        }

        var zone = await _clock.ZoneAsync(ct);
        var b = JsonSerializer.Deserialize<BookingRef>(referenceJson, Json)!;
        if (b.ClassId is not null)
        {
            var v = (await OwnVisitsAsync(b.ClientId, ct)).FirstOrDefault(x => x.ClassId == b.ClassId && !IsCancelled(x.AppointmentStatus?.Value) && x.LateCancelled != true);
            if (v?.Id is null) return null;
            return JsonSerializer.Serialize(new BookingDto(v.Id.Value, "class", b.ClassId,
                null, v.StartDateTime is null ? null : SiteClock.FromProvider(v.StartDateTime.Value, zone),
                v.EndDateTime is null ? null : SiteClock.FromProvider(v.EndDateTime.Value, zone), v.LocationId, v.StaffId), Json);
        }

        var wall = DateTimeOffset.Parse(b.StartWall!, CultureInfo.InvariantCulture).DateTime;
        var appt = (await OwnAppointmentsAsync(b.ClientId, ct)).FirstOrDefault(x => !IsCancelled(x.Status?.Value)
            && (x.PartnerExternalId == b.Partner || x.SessionTypeId == b.SessionTypeId && x.StartDateTime?.DateTime == wall));
        if (appt?.Id is null) return null;
        return JsonSerializer.Serialize(new BookingDto(appt.Id.Value, "appointment", null, b.SessionTypeId,
            appt.StartDateTime is null ? null : SiteClock.FromProvider(appt.StartDateTime.Value, zone),
            appt.EndDateTime is null ? null : SiteClock.FromProvider(appt.EndDateTime.Value, zone), appt.LocationId, appt.StaffId), Json);
    }
}
