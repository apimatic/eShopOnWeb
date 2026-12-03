using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The cancellation answer; a cancel that already happened answers the same way.</summary>
public sealed class StudioCancelDto
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public bool Canceled { get; set; } = true;
}

/// <summary>Studio bookings: what shoppers may see, who may book and cancel what, and once-only writes.</summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxRangeDays = 31;
    private const int LookAheadDays = 366;
    private static readonly TimeSpan WaitForFirstRequest = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromSeconds(90);

    private readonly StudioGateway _gw;
    private readonly StudioStore _store;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, StudioStore store, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _gw = gw;
        _store = store;
        _users = users;
        _logger = logger;
    }

    private static string Norm(string username) => username.Trim().ToUpperInvariant();

    private Task<T> ReadAsync<T>(string op, CancellationToken ct,
        Func<MindbodyPublicApiClient, string, string, CancellationToken, Task<T>> call) =>
        _gw.CallAsync(op, false, ct, call);

    // A write never takes the caller's token: a shopper whose app gave up must not leave a half-sent write.
    private Task<T> WriteAsync<T>(string op,
        Func<MindbodyPublicApiClient, string, string, CancellationToken, Task<T>> call) =>
        _gw.CallAsync(op, true, CancellationToken.None, call);

    private static async Task<(List<T> Items, int Total, bool Truncated)> PageAsync<T>(
        int maxPages, Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        var total = 0;
        var page = 0;
        for (; page < maxPages; page++)
        {
            var (items, reported) = await fetch(page * PageSize, PageSize);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = reported ?? all.Count;
            if (count == 0 || all.Count >= total) return (all, total, false);
        }
        return (all, total, all.Count < total);
    }

    // ================= 1. classes =================

    public async Task<StudioClassList> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var today = await _gw.TodayAsync(ct);
        var start = from ?? (to is null ? today : to.Value < today ? to.Value : today);
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");

        var programs = await OnlineProgramIdsAsync(RequestScheduleType.Class, ct);
        var (classes, total, truncated) = await PageAsync(5, (offset, limit) => ReadAsync("GetClasses", ct,
            async (c, site, auth, t) =>
            {
                var r = await c.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    RequestStartDateTime = StudioGateway.DayStart(start, zone),
                    RequestEndDateTime = StudioGateway.DayStart(end, zone),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t);
                return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse?.TotalResults);
            }));

        var now = _gw.Time.GetUtcNow();
        var result = new StudioClassList { TotalResults = total, Truncated = truncated };
        foreach (var cls in classes)
        {
            if (!IsOfferedToShoppers(cls, programs) || cls.StartDateTime is null || cls.EndDateTime is null) continue;
            var startTime = StudioGateway.FromStudioLocal(cls.StartDateTime.Value, zone);
            var endTime = StudioGateway.FromStudioLocal(cls.EndDateTime.Value, zone);
            var day = DateOnly.FromDateTime(startTime.DateTime);
            if (day < start || day > end || endTime <= now) continue;
            result.Classes.Add(ToClassDto(cls, startTime, endTime));
        }
        result.Classes.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return result;
    }

    private static bool IsOfferedToShoppers(Class cls, HashSet<int> onlineClassPrograms) =>
        cls.Id is not null
        && cls.IsCanceled != true
        && cls.Active != false
        && cls.IsAvailable == true
        && !(cls.MaxCapacity is { } max && cls.TotalBooked is { } booked && booked >= max)
        && cls.ClassDescription?.Program?.Id is { } program && onlineClassPrograms.Contains(program);

    private static StudioClassDto ToClassDto(Class cls, DateTimeOffset start, DateTimeOffset end) => new()
    {
        Id = cls.Id!.Value,
        Name = cls.ClassDescription?.Name,
        Description = cls.ClassDescription?.Description,
        StartTime = start,
        EndTime = end,
        LocationId = cls.Location?.Id,
        LocationName = cls.Location?.Name,
        Instructor = cls.Staff?.DisplayName ?? cls.Staff?.Name,
        SpotsLeft = cls.MaxCapacity is { } m && cls.TotalBooked is { } b ? Math.Max(0, m - b) : null,
    };

    private async Task<HashSet<int>> OnlineProgramIdsAsync(RequestScheduleType type, CancellationToken ct)
    {
        var (programs, _, _) = await PageAsync(5, (offset, limit) => ReadAsync("GetPrograms", ct,
            async (c, site, auth, t) =>
            {
                var r = await c.SiteApi.GetPrograms(new GetProgramsOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    RequestOnlineOnly = true,
                    RequestScheduleType = type,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t);
                return ((IReadOnlyList<MindbodyPublicApi.Models.Program>?)r.Programs, r.PaginationResponse?.TotalResults);
            }));
        return programs.Where(p => p.Id is not null).Select(p => p.Id!.Value).ToHashSet();
    }

    // ================= 2. session times =================

    public async Task<StudioSlotList> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");

        var zone = await _gw.GetZoneAsync(ct);
        var sessionType = await FindAppointmentSessionTypeAsync(sessionTypeId, ct);
        var minutes = sessionType.DefaultTimeLength
            ?? throw new StudioException(502, "The studio has not set a length for that session type.", "NoLength");

        var response = await ReadAsync("GetActiveSessionTimes", ct, (c, site, auth, t) =>
            c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = site,
                Authorization = auth,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: t));

        // The studio lists the times of day a session of this type may start; they do not depend on the day
        // and do not say whether a trainer is free, which is what the shopper asked for.
        var times = response.SessionTypeActiveSessionTimes?
            .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
            ?? [];
        var parsed = times
            .Select(s => TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod) ? tod : (TimeOnly?)null)
            .Where(tod => tod is not null).Select(tod => tod!.Value).Distinct().OrderBy(tod => tod).ToList();

        var result = new StudioSlotList { SessionTypeId = sessionTypeId, SessionTypeName = sessionType.Name };
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in parsed)
            {
                var wall = day.ToDateTime(tod);
                if (zone.IsInvalidTime(wall)) continue;
                var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                var end = TimeZoneInfo.ConvertTime(start.AddMinutes(minutes), zone);
                result.Slots.Add(new StudioSlotDto { StartTime = start, EndTime = end });
            }
        }
        return result;
    }

    /// <summary>A session type the studio offers online and that is of the appointment kind.</summary>
    private async Task<SessionType> FindAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var programs = await OnlineProgramIdsAsync(RequestScheduleType.Appointment, ct);
        var (types, _, _) = await PageAsync(10, (offset, limit) => ReadAsync("GetSessionTypes", ct,
            async (c, site, auth, t) =>
            {
                var r = await c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    RequestOnlineOnly = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t);
                return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
            }));
        return types.FirstOrDefault(s => s.Id == sessionTypeId && s.ProgramId is { } p && programs.Contains(p))
            ?? throw new StudioException(404, "The studio does not offer that session type.");
    }

    // ================= studio clients =================

    private static readonly string[] SupportedRequiredFields =
        ["FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation"];

    /// <summary>The studio client of this shopper, created once from their eShop identity on the first booking.</summary>
    private async Task<string> EnsureClientAsync(string username, StudioClientDetails details, CancellationToken ct)
    {
        var row = await _store.GetClientAsync(username);
        if (row is { Status: StudioClient.CREATED, MindbodyClientId: { Length: > 0 } existing }) return existing;

        var request = await PrepareNewClientAsync(username, details, ct);

        for (var round = 0; round < 3; round++)
        {
            if (await _store.TryClaimClientAsync(username))
                return await CreateClientAsync(username, request, ct);

            var deadline = DateTime.UtcNow + WaitForFirstRequest;
            while (true)
            {
                row = await _store.GetClientAsync(username);
                if (row is null) break;
                if (row.Status == StudioClient.CREATED && !string.IsNullOrEmpty(row.MindbodyClientId))
                    return row.MindbodyClientId;
                if (DateTime.UtcNow - row.CreatedUtc > ClaimStaleAfter)
                {
                    // The first request never finished: settle what it did before anyone creates a second client.
                    var found = await FindStudioClientAsync(request, ct);
                    if (found is not null)
                    {
                        await _store.SetClientCreatedAsync(username, found);
                        return found;
                    }
                    await _store.ReleaseClientAsync(username);
                    break;
                }
                if (DateTime.UtcNow >= deadline)
                    throw new StudioException(202, "Your studio profile is still being created; repeat the request shortly.", "Pending");
                await Task.Delay(400, ct);
            }
        }
        throw new StudioException(409, "Your studio profile could not be created; try again.", "ClientBusy");
    }

    private async Task<AddClientRequest> PrepareNewClientAsync(string username, StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need("firstName", d.FirstName);
        Need("lastName", d.LastName);
        Need("streetAddress", d.StreetAddress);
        Need("city", d.City);
        Need("state", d.State);
        Need("postalCode", d.PostalCode);
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        Need("mobilePhone", d.MobilePhone);
        Need("referredBy", d.ReferredBy);
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "dateOfBirth cannot be in the future.");

        // The home location must be one of the studio's locations, and 'how you heard of us' one of its referral types.
        var locations = await ReadAsync("GetLocations", ct, (c, site, auth, t) =>
            c.SiteApi.GetLocations(new GetLocationsOperationRequest { SiteId = site, Authorization = auth }, cancellationToken: t));
        var location = locations.Locations?.FirstOrDefault(l => l.Id == d.HomeLocationId)
            ?? throw new StudioException(400, "homeLocationId is not one of the studio's locations.");

        var referrals = await ReadAsync("GetClientReferralTypes", ct, (c, site, auth, t) =>
            c.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest { SiteId = site, Authorization = auth }, cancellationToken: t));
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        // Anything else the studio requires of a new client is a detail this app does not collect.
        var required = await ReadAsync("GetRequiredClientFields", ct, (c, site, auth, t) =>
            c.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest { SiteId = site, Authorization = auth }, cancellationToken: t));
        var unsupported = (required.RequiredClientFields ?? []).Where(f => !SupportedRequiredFields.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "The studio asks new clients for details this app cannot collect: " + string.Join(", ", unsupported) + ".", "UnsupportedRequiredFields");

        var user = await _users.FindByNameAsync(username);
        var email = string.IsNullOrWhiteSpace(user?.Email) ? null : user!.Email;
        if (email is null && (required.RequiredClientFields ?? []).Contains("Email", StringComparer.OrdinalIgnoreCase))
            throw new StudioException(422, "Your account has no email address, which the studio requires.", "NoEmail");

        return new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(d.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = location.Id },
        };
    }

    private async Task<string> CreateClientAsync(string username, AddClientRequest request, CancellationToken ct)
    {
        try
        {
            var response = await WriteAsync("AddClient", (c, site, auth, t) =>
                c.ClientApi.AddClient(new AddClientOperationRequest { SiteId = site, Authorization = auth, Body = request }, cancellationToken: t));
            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new StudioUnknownOutcomeException("The studio's answer did not name the new client.");
            await _store.SetClientCreatedAsync(username, id);
            return id;
        }
        catch (StudioUnknownOutcomeException ex)
        {
            // The studio may have created the client: look for it before anything is reported.
            string? found = null;
            var readOk = false;
            try
            {
                found = await FindStudioClientAsync(request, CancellationToken.None);
                readOk = true;
            }
            catch (StudioException)
            {
            }
            if (found is not null)
            {
                await _store.SetClientCreatedAsync(username, found);
                return found;
            }
            if (readOk)
            {
                await _store.ReleaseClientAsync(username);
                throw new StudioException(503, "Your studio profile could not be created; try again.", "ClientNotCreated", ex);
            }
            throw; // left as Creating: the next request settles it
        }
        catch (StudioException)
        {
            await _store.ReleaseClientAsync(username);
            throw;
        }
    }

    private async Task<string?> FindStudioClientAsync(AddClientRequest wanted, CancellationToken ct)
    {
        var search = wanted.Email ?? $"{wanted.FirstName} {wanted.LastName}";
        var (clients, _, _) = await PageAsync(3, (offset, limit) => ReadAsync("GetClients", ct,
            async (c, site, auth, t) =>
            {
                var r = await c.ClientApi.GetClients(new GetClientsOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    RequestSearchText = search,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t);
                return ((IReadOnlyList<ClientWithSuspensionInfo>?)r.Clients, r.PaginationResponse?.TotalResults);
            }));
        return clients.FirstOrDefault(c =>
            string.Equals(c.FirstName, wanted.FirstName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.LastName, wanted.LastName, StringComparison.OrdinalIgnoreCase)
            && (wanted.Email is null || string.Equals(c.Email, wanted.Email, StringComparison.OrdinalIgnoreCase)))?.Id;
    }

    private async Task<string> ExistingClientIdAsync(string username, string notFoundReason)
    {
        var row = await _store.GetClientAsync(username);
        if (row is { Status: StudioClient.CREATED, MindbodyClientId: { Length: > 0 } id }) return id;
        throw new StudioException(404, notFoundReason);
    }

    // ================= once-only writes =================

    private async Task<Once<T>> RunOnceAsync<T>(string key, Func<Task<T>> action, Func<Task<T?>> reconcile, CancellationToken ct)
        where T : class
    {
        for (var round = 0; round < 3; round++)
        {
            if (await _store.TryClaimAsync(key))
                return new Once<T>(await RunClaimedAsync(key, action, reconcile), false);

            // Someone has this claim: usually the first copy of a request the mobile app sent again.
            var deadline = DateTime.UtcNow + WaitForFirstRequest;
            while (true)
            {
                var claim = await _store.GetClaimAsync(key);
                if (claim is null) break; // released: take it ourselves
                if (claim.State == StudioClaim.DONE)
                    return new Once<T>(JsonSerializer.Deserialize<T>(claim.Result ?? "null"), false);
                if (DateTime.UtcNow - claim.CreatedUtc > ClaimStaleAfter)
                {
                    var settled = await reconcile();
                    if (settled is not null)
                    {
                        await _store.CompleteClaimAsync(key, JsonSerializer.Serialize(settled));
                        return new Once<T>(settled, false);
                    }
                    await _store.ReleaseClaimAsync(key);
                    break;
                }
                if (DateTime.UtcNow >= deadline) return new Once<T>(null, true);
                await Task.Delay(400, ct);
            }
        }
        return new Once<T>(null, true);
    }

    private async Task<T> RunClaimedAsync<T>(string key, Func<Task<T>> action, Func<Task<T?>> reconcile) where T : class
    {
        try
        {
            var result = await action();
            await _store.CompleteClaimAsync(key, JsonSerializer.Serialize(result));
            return result;
        }
        catch (StudioUnknownOutcomeException ex)
        {
            // The write may have landed: look before reporting anything.
            T? settled = null;
            var readOk = false;
            try
            {
                settled = await reconcile();
                readOk = true;
            }
            catch (StudioException)
            {
            }
            if (settled is not null)
            {
                await _store.CompleteClaimAsync(key, JsonSerializer.Serialize(settled));
                return settled;
            }
            if (readOk)
            {
                await _store.ReleaseClaimAsync(key);
                throw new StudioException(503, "The studio did not confirm the request; nothing was changed. Try again.", "NotConfirmed", ex);
            }
            throw; // claim stays Pending: the next copy of this request settles it
        }
        catch
        {
            await _store.ReleaseClaimAsync(key);
            throw;
        }
    }

    // ================= 3. book =================

    public async Task<Once<StudioBookingDto>> BookClassAsync(string username, int classId, StudioClientDetails details, CancellationToken ct)
    {
        var clientId = await EnsureClientAsync(username, details, ct);
        return await BookClassForClientAsync(username, clientId, classId, forShopper: true, ct);
    }

    private async Task<Once<StudioBookingDto>> BookClassForClientAsync(string username, string clientId, int classId, bool forShopper, CancellationToken ct)
    {
        var key = ClassClaimKey(username, classId);
        Class? cls = null;
        TimeZoneInfo? zone = null;

        async Task Locate()
        {
            if (cls is not null) return;
            (cls, zone) = await FindClassAsync(classId, forShopper, ct);
        }

        async Task<StudioBookingDto?> Reconcile()
        {
            await Locate();
            var day = DateOnly.FromDateTime(cls!.StartDateTime!.Value.DateTime);
            var visits = await ScheduleAsync(clientId, day, day, ct);
            var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
            return visit?.Id is { } id ? ToBooking(cls, zone!, id) : null;
        }

        return await RunOnceAsync(key, async () =>
        {
            await Locate();
            if (cls!.IsCanceled == true) throw new StudioException(409, "That class has been canceled.");
            if (cls.MaxCapacity is { } max && cls.TotalBooked is { } booked && booked >= max)
                throw new StudioException(409, "That class is full.");

            var response = await WriteAsync("AddClientToClass", (c, site, auth, t) =>
                c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        SendEmail = false,
                    },
                }, cancellationToken: t));
            var visitId = response.Visit?.Id
                ?? throw new StudioUnknownOutcomeException("The studio's answer did not name the booking.");
            return ToBooking(cls, zone!, visitId);
        }, Reconcile, ct);
    }

    private static string ClassClaimKey(string username, int classId) => $"class:{Norm(username)}:{classId}";

    private static StudioBookingDto ToBooking(Class cls, TimeZoneInfo zone, long bookingId) => new()
    {
        Kind = "class",
        BookingId = bookingId,
        ClassId = cls.Id,
        Name = cls.ClassDescription?.Name,
        StartTime = StudioGateway.FromStudioLocal(cls.StartDateTime!.Value, zone),
        EndTime = StudioGateway.FromStudioLocal(cls.EndDateTime ?? cls.StartDateTime.Value, zone),
    };

    /// <summary>
    /// Finds a class in the timetable by id. The studio only compares dates, and a lookup by id alone covers
    /// today only, so the search spans the coming year.
    /// </summary>
    private async Task<(Class Class, TimeZoneInfo Zone)> FindClassAsync(int classId, bool forShopper, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var today = await _gw.TodayAsync(ct);
        var response = await ReadAsync("GetClasses", ct, (c, site, auth, t) =>
            c.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = site,
                Authorization = auth,
                RequestClassIds = [classId],
                RequestStartDateTime = StudioGateway.DayStart(today, zone),
                RequestEndDateTime = StudioGateway.DayStart(today.AddDays(LookAheadDays), zone),
                RequestSchedulingWindow = forShopper ? true : null,
            }, cancellationToken: t));

        var cls = response.Classes?.FirstOrDefault(c => c.Id == classId && c.StartDateTime is not null);
        if (cls is null) throw new StudioException(404, "That class is not in the timetable.");

        if (forShopper)
        {
            var programs = await OnlineProgramIdsAsync(RequestScheduleType.Class, ct);
            if (cls.IsCanceled != true && cls.Active != false && cls.IsAvailable == true
                && cls.ClassDescription?.Program?.Id is { } p && programs.Contains(p))
                return (cls, zone);
            if (cls.IsCanceled == true) throw new StudioException(409, "That class has been canceled.");
            throw new StudioException(404, "That class is not available to book.");
        }
        return (cls, zone);
    }

    public async Task<Once<StudioBookingDto>> BookAppointmentAsync(string username, int sessionTypeId, DateTimeOffset startTime,
        long? staffId, StudioClientDetails details, CancellationToken ct)
    {
        var clientId = await EnsureClientAsync(username, details, ct);
        var key = $"appt:{Norm(username)}:{sessionTypeId}:{startTime.UtcDateTime:yyyyMMddHHmm}";
        var zone = await _gw.GetZoneAsync(ct);
        var wall = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(startTime, zone).DateTime, DateTimeKind.Unspecified);
        var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));

        async Task<StudioBookingDto?> Reconcile()
        {
            var day = DateOnly.FromDateTime(wall);
            var visits = await ScheduleAsync(clientId, day, day, ct);
            var visit = visits.FirstOrDefault(v => v.AppointmentId is not null && v.LateCancelled != true
                && v.StartDateTime is { } s && Math.Abs((s.DateTime - wall).TotalMinutes) < 1);
            return visit?.AppointmentId is { } id
                ? new StudioBookingDto
                {
                    Kind = "appointment",
                    BookingId = id,
                    SessionTypeId = sessionTypeId,
                    Name = visit.Name,
                    StartTime = start,
                    EndTime = visit.EndDateTime is { } e ? StudioGateway.FromStudioLocal(e, zone) : start,
                }
                : null;
        }

        var outcome = await RunOnceAsync(key, async () =>
        {
            var sessionType = await FindAppointmentSessionTypeAsync(sessionTypeId, ct);
            if (start <= _gw.Time.GetUtcNow()) throw new StudioException(422, "That time has already passed.");

            var candidates = await FindAvailabilitiesAsync(sessionTypeId, wall, staffId, ct);
            DateTimeOffset? end = sessionType.DefaultTimeLength is { } minutes
                ? new DateTimeOffset(wall.AddMinutes(minutes), zone.GetUtcOffset(wall.AddMinutes(minutes)))
                : null;

            // A working period is not a promise: the studio may still refuse a time (the trainer has something
            // booked there). A refusal changes nothing, so the next trainer who works then is tried.
            Appointment? appointment = null;
            StudioException? refusal = null;
            foreach (var candidate in candidates)
            {
                var trainer = candidate.Staff!.Id!.Value;
                var locationId = candidate.Location!.Id!.Value;
                try
                {
                    var response = await WriteAsync("AddAppointment", (c, site, auth, t) =>
                        c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = site,
                            Authorization = auth,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = locationId,
                                SessionTypeId = sessionTypeId,
                                StaffId = trainer,
                                StartDateTime = start,
                                EndDateTime = end,
                                ApplyPayment = false,
                                SendEmail = false,
                            },
                        }, cancellationToken: t));
                    appointment = response.Appointment
                        ?? throw new StudioUnknownOutcomeException("The studio's answer did not describe the appointment.");
                    break;
                }
                catch (StudioException ex) when (ex is not StudioUnknownOutcomeException && ex.Status == 422)
                {
                    refusal = ex;
                }
            }
            if (appointment is null)
                throw new StudioException(409, refusal?.Message ?? "No trainer is free to start that session then.", refusal?.Code ?? "NoTrainerFree");
            var bookingId = appointment.Id
                ?? throw new StudioUnknownOutcomeException("The studio's answer did not name the appointment.");

            // Remember which claim this appointment belongs to, so cancelling it frees the time to be booked again.
            await _store.SaveReferenceAsync(AppointmentReferenceKey(bookingId), key);
            return new StudioBookingDto
            {
                Kind = "appointment",
                BookingId = bookingId,
                SessionTypeId = sessionTypeId,
                Name = sessionType.Name,
                StartTime = start,
                EndTime = end ?? (appointment.EndDateTime is { } e ? StudioGateway.FromStudioLocal(e, zone) : start),
            };
        }, Reconcile, ct);
        return outcome;
    }

    private static string AppointmentReferenceKey(long appointmentId) => $"apptref:{appointmentId}";

    /// <summary>A trainer who is free to start a session of this type at this studio-local time.</summary>
    private async Task<List<Availability>> FindAvailabilitiesAsync(int sessionTypeId, DateTime wall, long? staffId, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var day = DateOnly.FromDateTime(wall);
        var (items, _, _) = await PageAsync(5, (offset, limit) => ReadAsync("GetBookableItems", ct,
            async (c, site, auth, t) =>
            {
                var r = await c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = StudioGateway.DayStart(day, zone),
                    // an end at the start of the same day would end the search before it began: take the whole day
                    RequestEndDate = StudioGateway.DayStart(day.AddDays(1), zone),
                    RequestStaffIds = staffId is null ? null : [staffId.Value],
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t);
                return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse?.TotalResults);
            }));

        // The studio sends these in its own local time; the last time a session may start is BookableEndDateTime.
        var matches = items.Where(a => a.StartDateTime is { } s && s.DateTime <= wall
            && (a.BookableEndDateTime ?? a.EndDateTime) is { } e && wall <= e.DateTime
            && a.Staff?.Id is not null && a.Location?.Id is not null
            && (staffId is null || a.Staff.Id == staffId)).ToList();
        return matches.Count > 0
            ? matches
            : throw new StudioException(409, "No trainer is free to start that session then.", "NoTrainerFree");
    }

    // ================= 4. cancel =================

    public Task<Once<StudioCancelDto>> CancelClassAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, "class", ct);

    public Task<Once<StudioCancelDto>> CancelAppointmentAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, "appointment", ct);

    private async Task<Once<StudioCancelDto>> CancelAsync(string username, long bookingId, string kind, CancellationToken ct)
    {
        // Ownership: only a booking on the caller's own studio client can be found, so another shopper's id is "not found".
        var clientId = await ExistingClientIdAsync(username, "You have no such booking.");
        var key = $"cancel-{kind}:{Norm(username)}:{bookingId}";
        var today = await _gw.TodayAsync(ct);

        VisitWithWaitlistInfo? Find(IEnumerable<VisitWithWaitlistInfo> visits) => kind == "class"
            ? visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null)
            : visits.FirstOrDefault(v => v.AppointmentId == bookingId);

        async Task<StudioCancelDto?> Reconcile()
        {
            var visits = await ScheduleAsync(clientId, today, today.AddDays(LookAheadDays), ct);
            var visit = Find(visits);
            return visit is null || visit.LateCancelled == true
                ? new StudioCancelDto { Kind = kind, BookingId = bookingId }
                : null;
        }

        return await RunOnceAsync(key, async () =>
        {
            var visits = await ScheduleAsync(clientId, today, today.AddDays(LookAheadDays), ct);
            var visit = Find(visits);
            if (visit is null) throw new StudioException(404, "You have no such booking.");

            if (kind == "class")
            {
                var classId = visit.ClassId!.Value;
                await WriteAsync("RemoveClientFromClass", (c, site, auth, t) =>
                    c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = site,
                        Authorization = auth,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClientId = clientId,
                            ClassId = classId,
                            VisitId = checked((int)bookingId),
                            SendEmail = false,
                        },
                    }, cancellationToken: t));
                await _store.ReleaseClaimAsync(ClassClaimKey(username, classId)); // the place may be booked again
            }
            else
            {
                await WriteAsync("UpdateAppointment", (c, site, auth, t) =>
                    c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = site,
                        Authorization = auth,
                        Body = new UpdateAppointmentRequest
                        {
                            AppointmentId = bookingId,
                            Execute = "cancel",
                            SendEmail = false,
                        },
                    }, cancellationToken: t));
                var reference = await _store.GetClaimAsync(AppointmentReferenceKey(bookingId));
                if (reference?.Result is { Length: > 0 } bookingKey)
                    await _store.ReleaseClaimAsync(bookingKey);
            }
            return new StudioCancelDto { Kind = kind, BookingId = bookingId };
        }, Reconcile, ct);
    }

    private async Task<List<VisitWithWaitlistInfo>> ScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var (visits, _, _) = await PageAsync(10, (offset, limit) => ReadAsync("GetClientSchedule", ct,
            async (c, site, auth, t) =>
            {
                var r = await c.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestStartDate = StudioGateway.DayStart(from, zone),
                    RequestEndDate = StudioGateway.DayStart(to, zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t);
                return ((IReadOnlyList<VisitWithWaitlistInfo>?)r.Visits, r.PaginationResponse?.TotalResults);
            }));
        return visits;
    }

    // ================= 5. trainers (staff only) =================

    public async Task<StudioTrainerList> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, total, truncated) = await PageAsync(20, (offset, limit) => ReadAsync("GetStaff", ct,
            async (c, site, auth, t) =>
            {
                var r = await c.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = site,
                    Authorization = auth,
                    RequestIncludeInactive = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t);
                return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse?.TotalResults);
            }));

        var result = new StudioTrainerList { TotalResults = total, Truncated = truncated };
        foreach (var s in staff.Where(s => s.Id is not null && (s.AppointmentInstructor == true || s.ClassTeacher == true)))
        {
            result.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id!.Value,
                Active = s.Active == true,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
                TeachesClasses = s.ClassTeacher == true,
                TeachesAppointments = s.AppointmentInstructor == true,
            });
        }
        return result;
    }

    // ================= 6. book for a shopper (staff only) =================

    public async Task<Once<StudioBookingDto>> AdminBookClassAsync(string shopper, int classId, CancellationToken ct)
    {
        var clientId = await ExistingClientIdAsync(shopper, "That shopper has no studio profile yet; they create it with their first booking.");
        return await BookClassForClientAsync(shopper, clientId, classId, forShopper: false, ct);
    }
}
