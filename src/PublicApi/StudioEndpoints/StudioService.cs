using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using Req = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio bookings on top of Mindbody. Stateless: everything is derived from Mindbody itself (the shopper's client is
/// found by a reference derived from their eShop identity), so any number of instances can serve the same shopper.
/// </summary>
public class StudioService
{
    private const int PageCap = 20;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(15);

    private readonly MindbodyGateway _gw;
    private readonly TimeProvider _time;
    private readonly IMemoryCache _cancelled;
    private readonly ILogger<StudioService> _logger;

    // Identical concurrent requests (the app resends when it gets no answer in time) share one run of the write.
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _inFlight = new();
    private readonly ReferenceCache<TimeZoneInfo> _zone = new(TimeSpan.FromHours(6));
    private readonly ReferenceCache<List<Location>> _locations = new(ReferenceTtl);
    private readonly ReferenceCache<List<string>> _referrals = new(ReferenceTtl);
    private readonly ReferenceCache<List<string>> _requiredFields = new(ReferenceTtl);
    private readonly ReferenceCache<List<SessionType>> _sessionTypes = new(ReferenceTtl);

    public StudioService(MindbodyGateway gateway, TimeProvider time, IMemoryCache cache, ILogger<StudioService> logger)
    {
        _cancelled = cache;
        _gw = gateway;
        _time = time;
        _logger = logger;
    }

    // ------------------------------------------------------------------ time

    private sealed class ReferenceCache<T> where T : class
    {
        private readonly TimeSpan _ttl;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private T? _value;
        private DateTimeOffset _loaded;

        public ReferenceCache(TimeSpan ttl) => _ttl = ttl;

        public async Task<T> GetAsync(Func<Task<T>> load, TimeProvider time)
        {
            var v = _value;
            if (v != null && time.GetUtcNow() - _loaded < _ttl) return v;
            await _gate.WaitAsync();
            try
            {
                v = _value;
                if (v != null && time.GetUtcNow() - _loaded < _ttl) return v;
                _value = v = await load();
                _loaded = time.GetUtcNow();
                return v;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct) => _zone.GetAsync(async () =>
    {
        var response = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetSites(
            new Req.SiteApi.GetSitesOperationRequest { Authorization = token },
            // this operation has no SiteId member; the site header is added per call
            new RequestOptions { Headers = [new HeaderParam("SiteId", _gw.SiteId)] },
            ct), ct);
        var name = response.Sites?.FirstOrDefault()?.TimeZone;
        try
        {
            if (!string.IsNullOrWhiteSpace(name)) return TimeZoneInfo.FindSystemTimeZoneById(name!);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "Site time zone {Zone} is not known on this host", name);
        }

        throw new StudioException(503, "The studio's time zone is not known; try again later.");
    }, _time);

    /// <summary>
    /// Mindbody sends date-times as the site's wall clock without any offset, and the SDK stamps the host's own offset on
    /// them. Only the wall clock is trustworthy: take it and attach the site's real offset for that moment.
    /// </summary>
    private static DateTimeOffset FromWall(DateTimeOffset raw, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(raw.DateTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTimeOffset WallOf(DateOnly day, TimeSpan timeOfDay, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue) + timeOfDay, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// Mindbody reads a booking's start as the site's wall clock and rejects the same time when it carries any offset (it
    /// converts it to UTC first; verified against the sandbox). The SDK's DateTimeOffset members always write an offset,
    /// so the start goes in through the model's additional-properties bag as a plain wall-clock string instead.
    /// </summary>
    private static AddAppointmentRequest WithWallStart(AddAppointmentRequest body, DateTime wall)
    {
        body.AdditionalProperties.Set("StartDateTime", wall.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
        return body;
    }

    private static DateOnly TodayIn(TimeZoneInfo zone, TimeProvider time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);

    private static DateOnly ParseDate(string? value, string name)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                || (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
                    && (d = DateOnly.FromDateTime(dto.DateTime)) == d)))
            return d;
        throw new StudioException(400, $"'{name}' must be a date such as 2026-03-15.");
    }

    // --------------------------------------------------------------- classes

    private static bool IsAttendable(Class c, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (FromWall(c.StartDateTime.Value, zone) <= now) return false;
        if (c.MaxCapacity is > 0 && (c.TotalBooked ?? 0) >= c.MaxCapacity) return false;
        if (c.WebCapacity is > 0 && (c.WebBooked ?? 0) >= c.WebCapacity) return false;
        return true;
    }

    private static int? SpotsLeft(Class c)
    {
        int? left = null;
        if (c.MaxCapacity is > 0) left = Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0));
        if (c.WebCapacity is > 0)
        {
            var web = Math.Max(0, c.WebCapacity.Value - (c.WebBooked ?? 0));
            left = left is null ? web : Math.Min(left.Value, web);
        }

        return left;
    }

    private async Task<(List<Class> Items, bool Complete)> FetchClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids,
        TimeZoneInfo zone, CancellationToken ct)
    {
        // The provider compares dates only; ask one day wider each side and cut on the real instants afterwards.
        var start = WallOf(from.AddDays(-1), TimeSpan.Zero, zone);
        var end = WallOf(to.AddDays(1), TimeSpan.Zero, zone);
        var (items, complete, _) = await MindbodyGateway.ReadPagesAsync<Class>(async (offset, limit) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.ClassApi.GetClasses(new Req.ClassApi.GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = ids,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, PageCap, ct);
        return (items, complete);
    }

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        using var cts = MindbodyGateway.Deadline(ct);
        var zone = await SiteZoneAsync(cts.Token);
        var today = TodayIn(zone, _time);
        DateOnly f, t;
        if (from is null && to is null) { f = today; t = today.AddDays(7); }
        else
        {
            f = from is null ? default : ParseDate(from, "from");
            t = to is null ? default : ParseDate(to, "to");
            if (from is null) f = t.AddDays(-7) < today ? today : t.AddDays(-7);
            if (to is null) t = f.AddDays(7);
        }

        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > 31) throw new StudioException(400, "The range may span at most 31 days.");

        var (classes, complete) = await FetchClassesAsync(f, t, null, zone, cts.Token);
        var now = _time.GetUtcNow();
        var rangeStart = WallOf(f, TimeSpan.Zero, zone);
        var rangeEnd = WallOf(t.AddDays(1), TimeSpan.Zero, zone);
        var list = classes
            .Where(c => IsAttendable(c, now, zone))
            .Select(c => (Class: c, Start: FromWall(c.StartDateTime!.Value, zone)))
            .Where(x => x.Start >= rangeStart && x.Start < rangeEnd)
            .OrderBy(x => x.Start).ThenBy(x => x.Class.Id)
            .Select(x => ToDto(x.Class, zone))
            .ToList();
        return new StudioClassListResponse(list, f.ToDateTime(TimeOnly.MinValue), t.ToDateTime(TimeOnly.MinValue), complete);
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        c.ClassDescription?.Description,
        FromWall(c.StartDateTime!.Value, zone),
        FromWall(c.EndDateTime!.Value, zone),
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft(c));

    /// <summary>One class by id from the timetable (today through 90 days out; yesterday for the end-of-day edge).</summary>
    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayIn(zone, _time);
        var (items, _) = await FetchClassesAsync(today, today.AddDays(90), [classId], zone, ct);
        return items.FirstOrDefault(c => c.Id == classId && c.StartDateTime != null && c.EndDateTime != null)
               ?? throw new StudioException(404, "That class is not in the studio's timetable.");
    }

    // --------------------------------------------------------- session times

    private Task<List<SessionType>> SessionTypesAsync(CancellationToken ct) => _sessionTypes.GetAsync(async () =>
    {
        var (items, complete, _) = await MindbodyGateway.ReadPagesAsync<SessionType>(async (offset, limit) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetSessionTypes(new Req.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, PageCap, ct);
        if (!complete) throw new StudioException(503, "The studio's session types could not be read completely; try again shortly.");
        return items;
    }, _time);

    private async Task<SessionType> OfferedSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await SessionTypesAsync(ct);
        var st = types.FirstOrDefault(x => x.Id == sessionTypeId && x.Type == Type1.Appointment && x.ResourceRequired != true);
        if (st == null) throw new StudioException(404, $"The studio does not offer one-to-one sessions of type {sessionTypeId}.");
        return st;
    }

    private async Task<List<TimeSpan>> SessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId]
            }, cancellationToken: ct), ct);
        var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId);
        var times = new List<TimeSpan>();
        foreach (var s in entry?.ActiveSessionTimes ?? [])
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                times.Add(ts);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
                times.Add(dto.TimeOfDay);
            else
                throw new StudioException(503, "The studio's session times could not be read; try again later.");
        }

        times.Sort();
        return times.Distinct().ToList();
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' are required.");
        var f = ParseDate(from, "from");
        var t = ParseDate(to, "to");
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > 31) throw new StudioException(400, "The range may span at most 31 days.");

        using var cts = MindbodyGateway.Deadline(ct);
        var zone = await SiteZoneAsync(cts.Token);
        var type = await OfferedSessionTypeAsync(sessionTypeId.Value, cts.Token);
        var grid = await SessionGridAsync(sessionTypeId.Value, cts.Token);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
        var now = _time.GetUtcNow();

        var slots = new List<StudioSlotDto>();
        for (var day = f; day <= t; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue) + time, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(wall)) continue; // does not exist on the DST-gap day
                var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                if (start <= now) continue;
                slots.Add(new StudioSlotDto(start, start + length));
            }
        }

        return new StudioSlotListResponse(sessionTypeId.Value, slots);
    }

    // --------------------------------------------------------------- clients

    public static string NormalizeUser(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) throw new StudioException(401, "You must be signed in.");
        return username.Trim().ToLowerInvariant();
    }

    /// <summary>The studio client reference derived from the eShop identity: the same shopper always gets the same one.</summary>
    public static string ClientRef(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeUser(username)));
        return "ESW" + Convert.ToHexString(hash, 0, 8);
    }

    private async Task<ClientWithSuspensionInfo?> FindClientAsync(string clientRef, CancellationToken ct)
    {
        var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClients(new Req.ClientApi.GetClientsOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestClientIDs = [clientRef],
            RequestIncludeInactive = true
        }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientRef, StringComparison.OrdinalIgnoreCase));
    }

    private Task<List<Location>> LocationsAsync(CancellationToken ct) => _locations.GetAsync(async () =>
    {
        var (items, complete, _) = await MindbodyGateway.ReadPagesAsync<Location>(async (offset, limit) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetLocations(new Req.SiteApi.GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, PageCap, ct);
        if (!complete) throw new StudioException(503, "The studio's locations could not be read completely; try again shortly.");
        return items;
    }, _time);

    private Task<List<string>> ReferralsAsync(CancellationToken ct) => _referrals.GetAsync(async () =>
    {
        var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientReferralTypes(
            new Req.ClientApi.GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token },
            cancellationToken: ct), ct);
        return r.ReferralTypes?.ToList() ?? [];
    }, _time);

    private Task<List<string>> RequiredFieldsAsync(CancellationToken ct) => _requiredFields.GetAsync(async () =>
    {
        var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetRequiredClientFields(
            new Req.ClientApi.GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token },
            cancellationToken: ct), ct);
        return r.RequiredClientFields?.ToList() ?? [];
    }, _time);

    // Fields the app collects, by the name the studio uses for them.
    private static readonly HashSet<string> CollectedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
        "ReferredBy", "HomeLocation", "Email"
    };

    /// <summary>Returns the shopper's studio client id, creating the client once from the eShop identity.</summary>
    private Task<string> EnsureClientAsync(string username, StudioClientDetails? details, CancellationToken ct)
    {
        var clientRef = ClientRef(username);
        return SingleFlight<string>("client:" + clientRef, async runCt =>
        {
            var existing = await FindClientAsync(clientRef, runCt);
            if (existing != null) return clientRef;

            var model = await ValidateNewClientAsync(username, clientRef, details, runCt);
            try
            {
                var response = await _gw.WriteAsync(token => _gw.Client.ClientApi.AddClient(
                    new Req.ClientApi.AddClientOperationRequest { SiteId = _gw.SiteId, Authorization = token, Body = model },
                    MindbodyGateway.WriteOptions, runCt), runCt);
                _logger.LogInformation("Studio client created for {ClientRef} (status {Status})", clientRef, response.Status);
                return clientRef;
            }
            catch (Exception ex) when (ex is UnknownOutcomeException || ex is StudioException { StatusCode: 422 or 409 })
            {
                // The write may have landed, or the provider may already hold this client (earlier attempt, another instance).
                if (await FindClientAsync(clientRef, runCt) != null) return clientRef;
                if (ex is UnknownOutcomeException)
                    throw new StudioException(503, "Your studio account could not be confirmed yet; please try again shortly.", ex, 5);
                throw;
            }
        }, ct);
    }

    private async Task<AddClientRequest> ValidateNewClientAsync(string username, string clientRef, StudioClientDetails? d, CancellationToken ct)
    {
        if (d == null)
            throw new StudioException(400, "This is your first booking: 'client' details are required (homeLocationId, firstName, lastName, "
                                           + "addressLine1, city, state, postalCode, dateOfBirth, mobilePhone, referredBy).");

        var missing = new List<string>();
        void Need(string? value, string name) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need(d.FirstName, "firstName"); Need(d.LastName, "lastName"); Need(d.AddressLine1, "addressLine1");
        Need(d.City, "city"); Need(d.State, "state"); Need(d.PostalCode, "postalCode");
        Need(d.DateOfBirth, "dateOfBirth"); Need(d.MobilePhone, "mobilePhone"); Need(d.ReferredBy, "referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "Missing client details: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(d.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "'dateOfBirth' must be a past date such as 1990-04-23.");

        var location = (await LocationsAsync(ct)).FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location == null)
            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referral = (await ReferralsAsync(ct)).FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw new StudioException(400, "'referredBy' must be one of: " + string.Join(", ", await ReferralsAsync(ct)) + ".");

        var unsupported = (await RequiredFieldsAsync(ct)).Where(f => !CollectedFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "The studio requires client details the app does not collect: " + string.Join(", ", unsupported) + ".");

        return new AddClientRequest
        {
            NewId = clientRef,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(dob.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = location.Id },
            Email = username.Contains('@') ? username : null,
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false
        };
    }

    // --------------------------------------------------------- single flight

    /// <summary>
    /// Identical in-flight requests share one run: the second waits for the first's result and returns it as its own.
    /// The run has its own budget and is not cancelled when a caller hangs up, so the app's resend finds it finished.
    /// </summary>
    private async Task<T> SingleFlight<T>(string key, Func<CancellationToken, Task<T>> work, CancellationToken callerCt)
    {
        var lazy = _inFlight.GetOrAdd(key, k => new Lazy<Task<object>>(async () =>
        {
            try
            {
                using var cts = MindbodyGateway.Deadline();
                return (await work(cts.Token))!;
            }
            finally
            {
                _inFlight.TryRemove(k, out _);
            }
        }));
        return (T)await lazy.Value.WaitAsync(callerCt);
    }

    // -------------------------------------------------------- class bookings

    private static bool IsLive(Visit v) =>
        v.LateCancelled != true && v.AppointmentStatus != AppointmentStatus.Cancelled && v.AppointmentStatus != AppointmentStatus.LateCancelled;

    private async Task<List<Visit>> VisitsAsync(string clientRef, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = WallOf(from, TimeSpan.Zero, zone);
        var end = WallOf(to.AddDays(1), TimeSpan.Zero, zone);
        var (items, complete, _) = await MindbodyGateway.ReadPagesAsync<Visit>(async (offset, limit) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientVisits(new Req.ClientApi.GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientRef,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, PageCap, ct);
        if (!complete) throw new StudioException(503, "Your bookings could not be read completely; try again shortly.");
        return items;
    }

    private StudioBookingDto ClassBooking(Visit v, Class? c, TimeZoneInfo zone) => new(
        v.Id!.Value, "class", v.ClassId, null, c?.Staff?.DisplayName,
        FromWall((c?.StartDateTime ?? v.StartDateTime)!.Value, zone),
        FromWall((c?.EndDateTime ?? v.EndDateTime)!.Value, zone),
        "Booked");

    public Task<StudioBookingDto> BookClassAsync(string? user, int? classId, StudioClientDetails? details, CancellationToken ct)
    {
        var username = NormalizeUser(user);
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        return BookClassCoreAsync(username, classId.Value, details, requireAttendable: true, createClient: true, ct);
    }

    /// <summary>A front-desk operator places an existing studio client in any class in the timetable.</summary>
    public Task<StudioBookingDto> BookClassForShopperAsync(string? shopper, int? classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.");
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        return BookClassCoreAsync(NormalizeUser(shopper), classId.Value, null, requireAttendable: false, createClient: false, ct);
    }

    private Task<StudioBookingDto> BookClassCoreAsync(string username, int classId, StudioClientDetails? details,
        bool requireAttendable, bool createClient, CancellationToken ct)
    {
        var clientRef = ClientRef(username);
        return SingleFlight<StudioBookingDto>($"book-class:{clientRef}:{classId}", async runCt =>
        {
            var zone = await SiteZoneAsync(runCt);
            var cls = await FindClassAsync(classId, zone, runCt);
            var now = _time.GetUtcNow();
            if (requireAttendable)
            {
                if (cls.IsCanceled == true || cls.Active == false) throw new StudioException(404, "That class is not open for booking.");
                if (!IsAttendable(cls, now, zone)) throw new StudioException(409, "That class has already started or is full.");
            }
            else
            {
                if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
                if (FromWall(cls.EndDateTime!.Value, zone) <= now) throw new StudioException(409, "That class has already ended.");
                if (cls.MaxCapacity is > 0 && (cls.TotalBooked ?? 0) >= cls.MaxCapacity) throw new StudioException(409, "That class is full.");
            }

            if (createClient) await EnsureClientAsync(username, details, runCt);
            else if (await FindClientAsync(clientRef, runCt) == null)
                throw new StudioException(404, "That shopper is not a studio client yet; they must make their first booking themselves.");

            var day = DateOnly.FromDateTime(FromWall(cls.StartDateTime!.Value, zone).DateTime);

            async Task<StudioBookingDto?> ExistingAsync()
            {
                var visits = await VisitsAsync(clientRef, day.AddDays(-1), day.AddDays(1), zone, runCt);
                var v = visits.FirstOrDefault(x => x.ClassId == classId && x.Id != null && IsLive(x));
                return v == null ? null : ClassBooking(v, cls, zone);
            }

            var already = await ExistingAsync();
            if (already != null) return already;

            try
            {
                var response = await _gw.WriteAsync(token => _gw.Client.ClassApi.AddClientToClass(new Req.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientRef, ClassId = classId, SendEmail = false }
                }, MindbodyGateway.WriteOptions, runCt), runCt);
                var visit = response.Visit;
                if (visit?.Id is null || visit.WaitlistEntryId != null)
                    throw new StudioException(409, "The class filled up; you were not booked.");
                _logger.LogInformation("Booked client {ClientRef} into class {ClassId} (visit {VisitId})", clientRef, classId, visit.Id);
                return new StudioBookingDto(visit.Id.Value, "class", classId, null, cls.Staff?.DisplayName,
                    FromWall(cls.StartDateTime!.Value, zone), FromWall(cls.EndDateTime!.Value, zone), "Booked");
            }
            catch (Exception ex) when (ex is UnknownOutcomeException || ex is StudioException { StatusCode: 422 or 409 })
            {
                // May have landed, or the provider already holds this booking (an earlier attempt, another instance).
                StudioBookingDto? found = null;
                try { found = await ExistingAsync(); }
                catch (StudioException) when (ex is UnknownOutcomeException) { }
                if (found != null) return found;
                if (ex is UnknownOutcomeException)
                    throw new StudioException(503, "Your booking could not be confirmed yet; please try again shortly.", ex, 5);
                throw;
            }
        }, ct);
    }

    public Task<StudioCancelResponse> CancelClassBookingAsync(string? user, long bookingId, CancellationToken ct)
    {
        var username = NormalizeUser(user);
        var clientRef = ClientRef(username);
        return SingleFlight<StudioCancelResponse>($"cancel-class:{clientRef}:{bookingId}", async runCt =>
        {
            var zone = await SiteZoneAsync(runCt);
            var today = TodayIn(zone, _time);

            async Task<Visit?> FindAsync() =>
                (await VisitsAsync(clientRef, today.AddDays(-60), today.AddDays(180), zone, runCt)).FirstOrDefault(v => v.Id == bookingId);

            var cancelKey = $"cancelled:class:{clientRef}:{bookingId}";
            if (await FindClientAsync(clientRef, runCt) == null) throw NotYours();
            var visit = await FindAsync();
            // The provider stops listing a visit once it is cancelled: a resent cancel is answered from what we recorded.
            if (visit == null) return _cancelled.TryGetValue(cancelKey, out _) ? new StudioCancelResponse(bookingId, "Cancelled") : throw NotYours();
            if (!IsLive(visit)) return Cancelled(cancelKey, bookingId);
            if (visit.ClassId is null || bookingId > int.MaxValue) throw NotYours();

            try
            {
                await _gw.WriteAsync(token => _gw.Client.ClassApi.RemoveClientFromClass(new Req.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest { ClassId = visit.ClassId.Value, ClientId = clientRef, VisitId = (int)bookingId, SendEmail = false }
                }, MindbodyGateway.WriteOptions, runCt), runCt);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException || ex is StudioException { StatusCode: 422 or 409 or 404 })
            {
                var after = await FindAsync();
                if (after == null || !IsLive(after)) return Cancelled(cancelKey, bookingId);
                if (ex is UnknownOutcomeException)
                    throw new StudioException(503, "Your cancellation could not be confirmed yet; please try again shortly.", ex, 5);
                throw;
            }

            return Cancelled(cancelKey, bookingId);
        }, ct);
    }

    private StudioCancelResponse Cancelled(string key, long bookingId)
    {
        _cancelled.Set(key, true, TimeSpan.FromDays(7));
        return new StudioCancelResponse(bookingId, "Cancelled");
    }

    private static StudioException NotYours() => new(404, "No such booking for you.");

    // ---------------------------------------------------- appointment bookings

    private static bool IsLive(Appointment a) =>
        a.Status != Status.Cancelled && a.Status != Status.LateCancelled;

    private async Task<List<Availability>> AvailabilitiesAsync(int sessionTypeId, DateOnly day, long? staffId, TimeZoneInfo zone, CancellationToken ct)
    {
        // asked one day wide: a query date is converted to UTC by the provider, which can move it a day on east-of-UTC sites
        var start = WallOf(day, TimeSpan.Zero, zone);
        var end = WallOf(day.AddDays(1), TimeSpan.Zero, zone);
        var (items, complete, _) = await MindbodyGateway.ReadPagesAsync<Availability>(async (offset, limit) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetBookableItems(new Req.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = start,
                RequestEndDate = end,
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, PageCap, ct);
        if (!complete) throw new StudioException(503, "Trainer availability could not be read completely; try again shortly.");
        return items;
    }

    private async Task<List<Appointment>> AppointmentsAsync(string clientRef, DateOnly from, DateOnly to, IReadOnlyList<int>? ids,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var (items, complete, _) = await MindbodyGateway.ReadPagesAsync<Appointment>(async (offset, limit) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetStaffAppointments(new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientRef,
                RequestAppointmentIds = ids,
                RequestStartDate = WallOf(from, TimeSpan.Zero, zone),
                RequestEndDate = WallOf(to, TimeSpan.Zero, zone),
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, PageCap, ct);
        if (!complete) throw new StudioException(503, "Your appointments could not be read completely; try again shortly.");
        return items;
    }

    private static StudioBookingDto AppointmentBooking(Appointment a, TimeZoneInfo zone, string? trainer) => new(
        a.Id!.Value, "appointment", null, a.SessionTypeId, trainer,
        a.StartDateTime is null ? null : FromWall(a.StartDateTime.Value, zone),
        a.EndDateTime is null ? null : FromWall(a.EndDateTime.Value, zone),
        "Booked");

    public Task<StudioBookingDto> BookAppointmentAsync(string? user, int? sessionTypeId, DateTimeOffset? startTime, long? staffId,
        StudioClientDetails? details, CancellationToken ct)
    {
        var username = NormalizeUser(user);
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (startTime is null) throw new StudioException(400, "'startTime' is required (ISO-8601 date-time with its UTC offset).");
        var clientRef = ClientRef(username);
        var instant = startTime.Value.ToUniversalTime();
        return SingleFlight<StudioBookingDto>($"book-appt:{clientRef}:{sessionTypeId}:{instant:O}", async runCt =>
        {
            var zone = await SiteZoneAsync(runCt);
            var type = await OfferedSessionTypeAsync(sessionTypeId.Value, runCt);
            var local = TimeZoneInfo.ConvertTime(instant, zone);
            var start = new DateTimeOffset(local.DateTime, local.Offset);
            if (start <= _time.GetUtcNow()) throw new StudioException(409, "That time has already passed.");

            var grid = await SessionGridAsync(sessionTypeId.Value, runCt);
            if (!grid.Contains(local.TimeOfDay))
                throw new StudioException(409, "That is not a time a session of this type can start.");

            var day = DateOnly.FromDateTime(local.DateTime);
            var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
            var open = (await AvailabilitiesAsync(sessionTypeId.Value, day, staffId, zone, runCt))
                .Where(a => a.StartDateTime != null && a.BookableEndDateTime != null && a.Staff?.Id != null && a.Location?.Id != null)
                .Where(a => a.StartDateTime!.Value.DateTime <= local.DateTime && local.DateTime <= a.BookableEndDateTime!.Value.DateTime)
                .OrderBy(a => a.Staff!.Id).ToList();
            if (open.Count == 0)
                throw new StudioException(409, staffId is null ? "No trainer is free at that time." : "That trainer is not free at that time.");
            var slot = open[0];

            await EnsureClientAsync(username, details, runCt);

            async Task<StudioBookingDto?> ExistingAsync()
            {
                var found = (await AppointmentsAsync(clientRef, day.AddDays(-1), day.AddDays(1), null, zone, runCt))
                    .FirstOrDefault(a => a.Id != null && a.SessionTypeId == sessionTypeId && IsLive(a)
                                         && a.StartDateTime != null && a.StartDateTime.Value.DateTime == local.DateTime);
                return found == null ? null : AppointmentBooking(found, zone, slot.Staff?.DisplayName);
            }

            var already = await ExistingAsync();
            if (already != null) return already;

            try
            {
                var response = await _gw.WriteAsync(token => _gw.Client.AppointmentApi.AddAppointment(new Req.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = WithWallStart(new AddAppointmentRequest
                    {
                        ClientId = clientRef,
                        LocationId = slot.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = slot.Staff!.Id,
                        ApplyPayment = false,
                        SendEmail = false,
                        PartnerExternalId = $"eshop:{clientRef}:{sessionTypeId}:{instant:yyyyMMddTHHmmss}"
                    }, local.DateTime)
                }, MindbodyGateway.WriteOptions, runCt), runCt);
                var appt = response.Appointment;
                if (appt?.Id is null) throw new StudioException(503, "The studio system did not confirm the booking; try again shortly.", null, 5);
                _logger.LogInformation("Booked client {ClientRef} into session type {Type} (appointment {Id})", clientRef, sessionTypeId, appt.Id);
                return AppointmentBooking(appt with
                {
                    StartDateTime = appt.StartDateTime ?? start,
                    EndDateTime = appt.EndDateTime ?? start + length,
                    SessionTypeId = appt.SessionTypeId ?? sessionTypeId
                }, zone, slot.Staff?.DisplayName);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException || ex is StudioException { StatusCode: 422 or 409 })
            {
                StudioBookingDto? found = null;
                try { found = await ExistingAsync(); }
                catch (StudioException) when (ex is UnknownOutcomeException) { }
                if (found != null) return found;
                if (ex is UnknownOutcomeException)
                    throw new StudioException(503, "Your booking could not be confirmed yet; please try again shortly.", ex, 5);
                throw;
            }
        }, ct);
    }

    public Task<StudioCancelResponse> CancelAppointmentBookingAsync(string? user, long bookingId, CancellationToken ct)
    {
        var username = NormalizeUser(user);
        var clientRef = ClientRef(username);
        return SingleFlight<StudioCancelResponse>($"cancel-appt:{clientRef}:{bookingId}", async runCt =>
        {
            var zone = await SiteZoneAsync(runCt);
            var today = TodayIn(zone, _time);

            async Task<Appointment?> FindAsync() =>
                (await AppointmentsAsync(clientRef, today.AddDays(-60), today.AddDays(180), [(int)bookingId], zone, runCt))
                .FirstOrDefault(a => a.Id == bookingId);

            if (await FindClientAsync(clientRef, runCt) == null) throw NotYours();
            var appt = await FindAsync();
            // Only this shopper's own appointments are returned (the read is filtered by their client reference).
            if (appt == null && _cancelled.TryGetValue($"cancelled:appt:{clientRef}:{bookingId}", out _))
                return new StudioCancelResponse(bookingId, "Cancelled"); // a resent cancel: the provider no longer lists it
            if (appt == null || (appt.ClientId != null && !string.Equals(appt.ClientId, clientRef, StringComparison.OrdinalIgnoreCase)))
                throw NotYours();
            if (!IsLive(appt)) return Cancelled($"cancelled:appt:{clientRef}:{bookingId}", bookingId);

            try
            {
                await _gw.WriteAsync(token => _gw.Client.AppointmentApi.UpdateAppointment(new Req.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false }
                }, MindbodyGateway.WriteOptions, runCt), runCt);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException || ex is StudioException { StatusCode: 422 or 409 or 404 })
            {
                var after = await FindAsync();
                if (after == null || !IsLive(after)) return Cancelled($"cancelled:appt:{clientRef}:{bookingId}", bookingId);
                if (ex is UnknownOutcomeException)
                    throw new StudioException(503, "Your cancellation could not be confirmed yet; please try again shortly.", ex, 5);
                throw;
            }

            return Cancelled($"cancelled:appt:{clientRef}:{bookingId}", bookingId);
        }, ct);
    }

    // -------------------------------------------------------------- trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        using var cts = MindbodyGateway.Deadline(ct);
        var (items, complete, total) = await MindbodyGateway.ReadPagesAsync<Staff>(async (offset, limit) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.StaffApi.GetStaff(new Req.StaffApi.GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: cts.Token), cts.Token);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, 50, cts.Token);

        // Without the permission to see staff contact details the provider silently omits them for everyone.
        if (items.Count > 0 && items.All(s => s.Email is null && s.HomePhone is null && s.MobilePhone is null && s.WorkPhone is null
                                              && s.Address is null && s.City is null && s.State is null && s.PostalCode is null && s.Country is null))
            throw new StudioException(424, "The studio staff login may not see trainers' contact details, so they cannot be shown.");

        var trainers = items.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone,
            s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active,
            s.ClassTeacher, s.AppointmentInstructor)).ToList();
        return new StudioTrainerListResponse(trainers, complete, total ?? trainers.Count);
    }
}
