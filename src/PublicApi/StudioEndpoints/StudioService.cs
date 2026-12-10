using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using ApptReq = MindbodyPublicApi.Requests.AppointmentApi;
using ClassReq = MindbodyPublicApi.Requests.ClassApi;
using ClientReq = MindbodyPublicApi.Requests.ClientApi;
using SiteReq = MindbodyPublicApi.Requests.SiteApi;
using StaffReq = MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioLocationDto(int? Id, string? Name);
public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, StudioLocationDto? Location, int? SpotsLeft);
public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, int TotalResults, bool Truncated);
public record StudioSlotDto(string StartTime, string EndTime);
public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool Truncated);
public record StudioBookingDto(string BookingId, int? ClassId, int? SessionTypeId, string? StartTime, string? EndTime, string Status);
public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    string? Bio, string? ImageUrl);
public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated);

/// <summary>The details the studio asks of every new client; only read when the shopper has no studio client yet.</summary>
public class StudioProfile
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioProfile
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfile
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

/// <summary>All calls to Mindbody. Every SDK failure leaves here as a <see cref="StudioException"/>.</summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxClassDays = 31;
    private const int MaxSlotDays = 62;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyPublicApiClient client, StaffTokenProvider tokens, Converge converge, IMemoryCache cache,
        IOptions<MindbodySettings> settings, ILogger<StudioService> logger)
    {
        _client = client;
        _tokens = tokens;
        _converge = converge;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    private string SiteId => _settings.SiteId!;

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs a call with the staff token, re-issuing it once if Mindbody rejects it; translates every SDK failure.</summary>
    private async Task<T> Call<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        string token = await Guard(() => _tokens.GetAsync(ct), ct);
        try
        {
            return await Guard(() => call(token), ct);
        }
        catch (StudioException ex) when (ex.InnerException is ApiException { StatusCode: HttpStatusCode.Unauthorized })
        {
            token = await Guard(() => _tokens.GetAsync(ct, rejected: token), ct);
            return await Guard(() => call(token), ct);
        }
    }

    private async Task<T> Guard<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Studio response unreadable: {Status} {Target}", (int)ex.StatusCode, ex.TargetType.Name);
            throw new StudioException(424, "studio_unreadable_response", "The studio system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var (code, message) = ProviderErrors.Read(ex);
            _logger.LogWarning("Studio call refused: {Method} status {Status} code {Code}", ex.Method, (int)ex.StatusCode, code);
            int status = (int)ex.StatusCode switch
            {
                404 => 404,
                401 or 403 => 424, // our login, not the caller's fault
                429 => 424,
                >= 400 and < 500 => 422,
                _ => 424,
            };
            if (status == 424) message = "The studio system is not available for this request right now.";
            throw new StudioException(status, code, message, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Studio call timed out: {Method}", ex.Method);
            throw new StudioException(424, "studio_timeout", "The studio system did not answer in time. Please try again.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Studio unreachable: {Method}", ex.Method);
            throw new StudioException(424, "studio_unreachable", "The studio system could not be reached. Please try again.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Studio credentials missing or not applicable");
            throw new StudioException(424, "studio_credentials", "The studio system is not available for this request right now.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(424, "studio_timeout", "The studio system did not answer in time. Please try again.");
        }
    }

    private static CancellationTokenSource ReadBudget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>A write runs on the budget alone, so a caller hanging up never cuts it after the provider may have acted.</summary>
    private static CancellationTokenSource WriteBudget() => new(Budget);

    private async Task<IReadOnlyList<T>> Walk<T>(Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct, StrongBox truncated)
    {
        var all = new List<T>();
        int offset = 0;
        for (int i = 0; i < MaxPages; i++)
        {
            var (items, total) = await page(offset);
            if (items is { Count: > 0 }) all.AddRange(items);
            offset += PageSize;
            if (items is null || items.Count == 0 || total is null || offset >= total) return all;
        }
        truncated.Value = true;
        return all;
    }

    public sealed class StrongBox { public bool Value; }

    // ---------------------------------------------------------------- time

    private async Task<TimeZoneInfo> SiteZone(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:tz", out TimeZoneInfo? cached) && cached is not null) { _zone = cached; return cached; }
        var sites = await Call(token => _client.SiteApi.GetSites(new SiteReq.GetSitesOperationRequest
        {
            RequestSiteIds = new[] { int.Parse(SiteId, CultureInfo.InvariantCulture) },
            Authorization = token,
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // GetSites' request record has no SiteId member; the site header is added per call.
            Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("siteId", SiteId) },
        }, ct), ct);
        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo tz;
        try
        {
            tz = TimeZoneInfo.FindSystemTimeZoneById(id ?? "");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("Studio site time zone '{Zone}' is not known on this host", id);
            throw new StudioException(424, "studio_time_zone", "The studio's time zone could not be determined.");
        }
        _cache.Set("studio:tz", tz, TimeSpan.FromHours(6));
        _zone = tz;
        return tz;
    }

    /// <summary>Mindbody answers class and session times as site-local wall-clock times without an offset.</summary>
    private static DateTime Wall(DateTimeOffset value) => value.DateTime;

    private static string Iso(DateTime wall, TimeZoneInfo tz)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = tz.IsInvalidTime(wall) ? tz.GetUtcOffset(wall.AddHours(1)) : tz.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture);
    }

    private TimeZoneInfo? _zone;

    /// <summary>GetStaffAppointments answers start times as UTC clock readings without an offset; this is the site's wall clock.</summary>
    private static DateTime ListedWall(DateTimeOffset utcReading, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcReading.DateTime, DateTimeKind.Utc), tz);

    /// <summary>
    /// A site-local wall-clock time, sent with the site's offset for that date. Mindbody converts the offset it is
    /// sent into site time, so a zero offset would move a date to the previous day.
    /// </summary>
    private DateTimeOffset ToProvider(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var zone = _zone;
        if (zone is null) return new DateTimeOffset(wall, TimeSpan.Zero);
        return new DateTimeOffset(wall, zone.IsInvalidTime(wall) ? zone.GetUtcOffset(wall.AddHours(1)) : zone.GetUtcOffset(wall));
    }

    /// <summary>A calendar date (birth date) is kept as given, at zero offset.</summary>
    private static DateTimeOffset ToProviderDate(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static DateTime NowWall(TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime;

    // ---------------------------------------------------------------- 1. classes

    private static bool Listed(Class c, DateTime nowWall) =>
        c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null
        && c.IsCanceled != true && c.Active == true && c.HideCancel != true
        && Wall(c.StartDateTime.Value) > nowWall
        && !(c.MaxCapacity is { } cap && c.TotalBooked is { } booked && booked >= cap);

    public async Task<StudioClassListDto> ListClasses(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        var tz = await SiteZone(cts.Token);
        var now = NowWall(tz);
        var start = from ?? DateOnly.FromDateTime(now);
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassDays)
            throw new StudioException(400, "range_too_large", $"A class list may cover at most {MaxClassDays} days.");

        var truncated = new StrongBox();
        var classes = await Walk(async offset =>
        {
            var r = await Call(token => _client.ClassApi.GetClasses(new ClassReq.GetClassesOperationRequest
            {
                RequestStartDateTime = ToProvider(start.ToDateTime(TimeOnly.MinValue)),
                RequestEndDateTime = ToProvider(end.ToDateTime(TimeOnly.MinValue)),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
                SiteId = SiteId, Authorization = token,
            }, cancellationToken: cts.Token), cts.Token);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, cts.Token, truncated);

        var listed = classes
            .Where(c => Listed(c, now))
            .Where(c => DateOnly.FromDateTime(Wall(c.StartDateTime!.Value)) >= start && DateOnly.FromDateTime(Wall(c.StartDateTime!.Value)) <= end)
            .OrderBy(c => c.StartDateTime!.Value.DateTime).ThenBy(c => c.Id)
            .Select(c => ToDto(c, tz))
            .ToList();
        return new StudioClassListDto(listed, listed.Count, truncated.Value);
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo tz) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        Iso(Wall(c.StartDateTime!.Value), tz),
        Iso(Wall(c.EndDateTime!.Value), tz),
        c.Location is null ? null : new StudioLocationDto(c.Location.Id, c.Location.Name),
        c.MaxCapacity is { } m && c.TotalBooked is { } b ? Math.Max(0, m - b) : null);

    // ---------------------------------------------------------------- 2. session times

    private async Task<SessionType> RequireSessionType(int id, string? token, CancellationToken ct)
    {
        var all = new List<SessionType>();
        var truncated = new StrongBox();
        var types = await Walk(async offset =>
        {
            var r = await Call(t => _client.SiteApi.GetSessionTypes(new SiteReq.GetSessionTypesOperationRequest
            {
                RequestLimit = PageSize,
                RequestOffset = offset,
                SiteId = SiteId, Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct, truncated);
        // Class and enrollment session types are booked as classes; only one-to-one types have session times.
        return types.FirstOrDefault(t => t.Id == id && t.Type?.Is("Appointment") == true)
            ?? throw new StudioException(404, "unknown_session_type", $"Session type {id} is not a one-to-one session that can be booked.");
    }

    public async Task<StudioSlotListDto> ListSlots(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "missing_session_type", "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "missing_range", "'from' and 'to' are required.");
        if (to < from) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber > MaxSlotDays)
            throw new StudioException(400, "range_too_large", $"Session times may cover at most {MaxSlotDays} days.");

        using var cts = ReadBudget(ct);
        var tz = await SiteZone(cts.Token);
        var type = await RequireSessionType(sessionTypeId.Value, null, cts.Token);
        var grid = await Call(token => _client.AppointmentApi.GetActiveSessionTimes(new ApptReq.GetActiveSessionTimesOperationRequest
        {
            RequestSessionTypeIds = new[] { sessionTypeId.Value },
            SiteId = SiteId, Authorization = token,
        }, cancellationToken: cts.Token), cts.Token);

        var times = grid.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? new List<string>();
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? type.StaffTimeLength ?? 60);
        var now = NowWall(tz);
        var slots = new List<StudioSlotDto>();
        foreach (var t in times.Select(x => TimeOnly.TryParse(x, CultureInfo.InvariantCulture, out var p) ? (TimeOnly?)p : null).Where(x => x is not null).OrderBy(x => x))
        {
            for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
            {
                var start = day.ToDateTime(t!.Value);
                if (start <= now) continue;
                slots.Add(new StudioSlotDto(Iso(start, tz), Iso(start + length, tz)));
            }
        }
        slots = slots.OrderBy(s => DateTimeOffset.Parse(s.StartTime, CultureInfo.InvariantCulture)).ToList();
        return new StudioSlotListDto(sessionTypeId.Value, slots, false);
    }

    // ---------------------------------------------------------------- clients

    public static string ClientKey(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "es" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private async Task<ClientWithSuspensionInfo?> FindClient(string clientId, CancellationToken ct)
    {
        var r = await Call(token => _client.ClientApi.GetClients(new ClientReq.GetClientsOperationRequest
        {
            RequestClientIDs = new[] { clientId },
            RequestIncludeInactive = true,
            RequestLimit = 10,
            SiteId = SiteId, Authorization = token,
        }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The caller's studio client, created once from their eShop identity with the first booking.</summary>
    private async Task<string> EnsureClient(string userName, StudioProfile? profile, CancellationToken ct)
    {
        var id = ClientKey(userName);
        if (await FindClient(id, ct) is not null) return id;

        var request = await ValidateProfile(userName, profile, ct);
        var created = await _converge.Once<ClientWithSuspensionInfo>("client:" + id,
            c => FindClient(id, c),
            async c =>
            {
                await Call(token => _client.ClientApi.AddClient(new ClientReq.AddClientOperationRequest
                {
                    SiteId = SiteId, Authorization = token,
                    Body = request with { NewId = id },
                }, cancellationToken: c), c);
                return await FindClient(id, c)
                       ?? throw new StudioException(424, "studio_client_missing", "The studio account could not be confirmed.");
            }, ct);
        _logger.LogInformation("Studio client ready {ClientId}", created.Id);
        return id;
    }

    private async Task<AddClientRequest> ValidateProfile(string userName, StudioProfile? p, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        if (p is null)
            throw new StudioException(400, "profile_required",
                "This is your first booking: provide homeLocationId, firstName, lastName, addressLine1, city, state, postalCode, birthDate, mobilePhone and referredBy.");
        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        Need("firstName", p.FirstName); Need("lastName", p.LastName); Need("addressLine1", p.AddressLine1);
        Need("city", p.City); Need("state", p.State); Need("postalCode", p.PostalCode);
        Need("mobilePhone", p.MobilePhone); Need("referredBy", p.ReferredBy);
        if (p.BirthDate is null) missing.Add("birthDate");
        if (missing.Count > 0)
            throw new StudioException(400, "profile_incomplete", "Missing details for your first booking: " + string.Join(", ", missing) + ".");
        if (p.BirthDate!.Value >= DateOnly.FromDateTime(DateTime.UtcNow) || p.BirthDate.Value.Year < 1900)
            throw new StudioException(400, "invalid_birth_date", "birthDate must be a date in the past.");

        var locations = await Call(token => _client.SiteApi.GetLocations(new SiteReq.GetLocationsOperationRequest
        { RequestLimit = PageSize, Authorization = token }, cancellationToken: ct), ct);
        if (locations.Locations?.Any(l => l.Id == p.HomeLocationId) != true)
            throw new StudioException(400, "unknown_location", $"homeLocationId {p.HomeLocationId} is not a studio location.");

        var referrals = await Call(token => _client.ClientApi.GetClientReferralTypes(new ClientReq.GetClientReferralTypesOperationRequest
        { Authorization = token }, cancellationToken: ct), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "unknown_referral", "referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");

        string? email = userName.Contains('@') ? userName.Trim() : null;
        var required = await Call(token => _client.ClientApi.GetRequiredClientFields(new ClientReq.GetRequiredClientFieldsRequest
        { Authorization = token }, cancellationToken: ct), ct);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation", "HomeLocationId" };
        if (email is not null) known.Add("Email");
        var unmet = (required.RequiredClientFields ?? Array.Empty<string>()).Where(f => !known.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(400, "profile_field_required", "The studio also requires: " + string.Join(", ", unmet) + ".");

        return new AddClientRequest
        {
            FirstName = p.FirstName!.Trim(),
            LastName = p.LastName!.Trim(),
            AddressLine1 = p.AddressLine1!.Trim(),
            City = p.City!.Trim(),
            State = p.State!.Trim(),
            PostalCode = p.PostalCode!.Trim(),
            BirthDate = ToProviderDate(p.BirthDate.Value),
            MobilePhone = p.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = p.HomeLocationId },
            Email = email,
            SendAccountEmails = false,
            SendScheduleEmails = false,
        };
    }

    // ---------------------------------------------------------------- 3a. class booking

    private async Task<Class> RequireClass(int classId, bool forAdmin, TimeZoneInfo tz, CancellationToken ct)
    {
        var now = NowWall(tz);
        var today = DateOnly.FromDateTime(now);
        var truncated = new StrongBox();
        var classes = await Walk(async offset =>
        {
            var r = await Call(token => _client.ClassApi.GetClasses(new ClassReq.GetClassesOperationRequest
            {
                RequestClassIds = new[] { classId },
                RequestStartDateTime = ToProvider(today.ToDateTime(TimeOnly.MinValue)),
                RequestEndDateTime = ToProvider(today.AddDays(365).ToDateTime(TimeOnly.MinValue)),
                RequestSchedulingWindow = false,
                RequestLimit = PageSize,
                RequestOffset = offset,
                SiteId = SiteId, Authorization = token,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct, truncated);
        var cls = classes.FirstOrDefault(c => c.Id == classId)
                  ?? throw new StudioException(404, "unknown_class", $"Class {classId} was not found in the timetable.");
        if (cls.IsCanceled == true) throw new StudioException(409, "class_canceled", "That class has been canceled.");
        if (cls.StartDateTime is null || Wall(cls.StartDateTime.Value) <= now)
            throw new StudioException(409, "class_started", "That class has already started.");
        if (!forAdmin)
        {
            if (!Listed(cls, now))
            {
                bool full = cls.MaxCapacity is { } cap && cls.TotalBooked is { } b && b >= cap;
                throw full
                    ? new StudioException(409, "class_full", "That class is full.")
                    : new StudioException(404, "class_not_available", "That class is not open for booking.");
            }
        }
        return cls;
    }

    private static bool IsBooked(Visit v) =>
        v.Action?.Is("Removed") != true
        && v.LateCancelled != true
        && v.AppointmentStatus?.Is("Cancelled") != true
        && v.AppointmentStatus?.Is("LateCancelled") != true;

    private async Task<IReadOnlyList<Visit>> ClientVisits(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var truncated = new StrongBox();
        var visits = await Walk(async offset =>
        {
            var r = await Call(token => _client.ClientApi.GetClientVisits(new ClientReq.GetClientVisitsOperationRequest
            {
                RequestClientId = clientId,
                RequestStartDate = ToProvider(from.ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = ToProvider(to.AddDays(1).ToDateTime(TimeOnly.MinValue)), // the end date is exclusive of its own hours
                RequestLimit = PageSize,
                RequestOffset = offset,
                SiteId = SiteId, Authorization = token,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct, truncated);
        if (truncated.Value)
            throw new StudioException(424, "studio_incomplete", "The studio bookings could not be read completely. Please try again.");
        return visits;
    }

    private async Task<StudioBookingDto> BookClass(string clientId, Class cls, TimeZoneInfo tz, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var day = DateOnly.FromDateTime(Wall(cls.StartDateTime!.Value));
        var visit = await _converge.Once<Visit>($"class:{clientId}:{classId}",
            async c => (await ClientVisits(clientId, day, day, c)).FirstOrDefault(v => v.ClassId == classId && v.Id is not null && IsBooked(v)),
            async c =>
            {
                await Call(token => _client.ClassApi.AddClientToClass(new ClassReq.AddClientToClassOperationRequest
                {
                    SiteId = SiteId, Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                }, cancellationToken: c), c);
                return (await ClientVisits(clientId, day, day, c)).FirstOrDefault(v => v.ClassId == classId && v.Id is not null && IsBooked(v))
                       ?? throw new StudioException(424, "studio_booking_unconfirmed", "The booking could not be confirmed. Please try again.");
            }, ct);
        return new StudioBookingDto(BookingId("class", clientId, visit.Id!.Value), classId, null,
            Iso(Wall(cls.StartDateTime.Value), tz), Iso(Wall(cls.EndDateTime ?? cls.StartDateTime.Value), tz), "booked");
    }

    public async Task<StudioBookingDto> BookClassForCaller(string userName, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId is null) throw new StudioException(400, "missing_class", "'classId' is required.");
        using var cts = WriteBudget();
        var tz = await SiteZone(cts.Token);
        var cls = await RequireClass(request.ClassId.Value, forAdmin: false, tz, cts.Token);
        var clientId = await EnsureClient(userName, request, cts.Token);
        return await BookClass(clientId, cls, tz, cts.Token);
    }

    public async Task<StudioBookingDto> BookClassForShopper(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "missing_shopper", "'shopper' is required.");
        if (request.ClassId is null) throw new StudioException(400, "missing_class", "'classId' is required.");
        using var cts = WriteBudget();
        var tz = await SiteZone(cts.Token);
        var clientId = ClientKey(request.Shopper);
        if (await FindClient(clientId, cts.Token) is null)
            throw new StudioException(404, "unknown_shopper", "That shopper has no studio account yet.");
        var cls = await RequireClass(request.ClassId.Value, forAdmin: true, tz, cts.Token);
        return await BookClass(clientId, cls, tz, cts.Token);
    }

    // ---------------------------------------------------------------- 3b. appointment booking

    private async Task<IReadOnlyList<Appointment>> ClientAppointments(string clientId, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var truncated = new StrongBox();
        var list = await Walk(async offset =>
        {
            var r = await Call(token => _client.AppointmentApi.GetStaffAppointments(new ApptReq.GetStaffAppointmentsOperationRequest
            {
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = ToProvider(from.ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = ToProvider(to.AddDays(1).ToDateTime(TimeOnly.MinValue)), // the end date is exclusive of its own hours
                RequestLimit = PageSize,
                RequestOffset = offset,
                SiteId = SiteId, Authorization = token,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct, truncated);
        if (truncated.Value)
            throw new StudioException(424, "studio_incomplete", "The studio bookings could not be read completely. Please try again.");
        return list;
    }

    private static bool IsLive(Appointment a) =>
        a.Status?.Is("Cancelled") != true && a.Status?.Is("LateCancelled") != true && a.Status?.Is("NoShow") != true;

    public async Task<StudioBookingDto> BookAppointment(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null) throw new StudioException(400, "missing_session_type", "'sessionTypeId' is required.");
        if (request.StartTime is null) throw new StudioException(400, "missing_start_time", "'startTime' is required (ISO-8601 with offset).");
        using var cts = WriteBudget();
        var tz = await SiteZone(cts.Token);
        var type = await RequireSessionType(request.SessionTypeId.Value, null, cts.Token);

        // The requested instant, as the studio's wall clock.
        var wall = TimeZoneInfo.ConvertTime(request.StartTime.Value, tz).DateTime;
        if (wall <= NowWall(tz)) throw new StudioException(409, "time_past", "That session time has already passed.");
        var day = DateOnly.FromDateTime(wall);

        var grid = await Call(token => _client.AppointmentApi.GetActiveSessionTimes(new ApptReq.GetActiveSessionTimesOperationRequest
        {
            RequestSessionTypeIds = new[] { request.SessionTypeId.Value },
            SiteId = SiteId, Authorization = token,
        }, cancellationToken: cts.Token), cts.Token);
        var times = grid.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == request.SessionTypeId)?.ActiveSessionTimes ?? new List<string>();
        bool onGrid = times.Any(t => TimeOnly.TryParse(t, CultureInfo.InvariantCulture, out var p) && p == TimeOnly.FromDateTime(wall));
        if (!onGrid) throw new StudioException(409, "not_a_session_time", "That is not a time a session of this type can start.");

        var bookable = await Call(token => _client.AppointmentApi.GetBookableItems(new ApptReq.GetBookableItemsOperationRequest
        {
            RequestSessionTypeIds = new[] { request.SessionTypeId.Value },
            RequestStartDate = ToProvider(day.ToDateTime(TimeOnly.MinValue)),
            RequestEndDate = ToProvider(day.ToDateTime(TimeOnly.MinValue)),
            RequestLimit = PageSize,
            SiteId = SiteId, Authorization = token,
        }, cancellationToken: cts.Token), cts.Token);
        var slot = (bookable.Availabilities ?? Array.Empty<Availability>())
            .Where(a => a.Staff?.Id is not null && a.Location?.Id is not null && a.StartDateTime is not null)
            .Where(a => request.LocationId is null || a.Location!.Id == request.LocationId)
            .Where(a => Wall(a.StartDateTime!.Value) <= wall && wall <= Wall(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime!.Value))
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault()
            ?? throw new StudioException(409, "time_not_bookable", "No trainer is free for that session time.");

        var clientId = await EnsureClient(userName, request, cts.Token);
        int sessionTypeId = request.SessionTypeId.Value;
        var appt = await _converge.Once<Appointment>($"appt:{clientId}:{sessionTypeId}:{wall:O}",
            async c => (await ClientAppointments(clientId, day.AddDays(-1), day.AddDays(1), null, c))
                .FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime is not null && ListedWall(a.StartDateTime.Value, tz) == wall && a.Id is not null && IsLive(a)),
            async c =>
            {
                var added = await Call(token => _client.AppointmentApi.AddAppointment(new ApptReq.AddAppointmentOperationRequest
                {
                    SiteId = SiteId, Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = slot.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = slot.Staff!.Id,
                        StartDateTime = ToProvider(wall),
                        ApplyPayment = false,
                        SendEmail = false,
                    },
                }, cancellationToken: c), c);
                return added.Appointment is { Id: not null } a ? a
                    : (await ClientAppointments(clientId, day.AddDays(-1), day.AddDays(1), null, c))
                        .FirstOrDefault(x => x.SessionTypeId == sessionTypeId && x.StartDateTime is not null && ListedWall(x.StartDateTime.Value, tz) == wall && x.Id is not null && IsLive(x))
                      ?? throw new StudioException(424, "studio_booking_unconfirmed", "The booking could not be confirmed. Please try again.");
            }, cts.Token);

        // The appointment matched on its start, so the start is the one requested; its length is the booked duration.
        var length = appt.StartDateTime is not null && appt.EndDateTime is not null && appt.EndDateTime > appt.StartDateTime
            ? appt.EndDateTime.Value - appt.StartDateTime.Value
            : TimeSpan.FromMinutes(type.DefaultTimeLength ?? type.StaffTimeLength ?? 60);
        return new StudioBookingDto(BookingId("appt", clientId, appt.Id!.Value), null, sessionTypeId,
            Iso(wall, tz), Iso(wall + length, tz), "booked");
    }

    // ---------------------------------------------------------------- 4. cancel

    /// <summary>
    /// A booking id is the provider's id plus a tag proving it was issued for this client. Mindbody drops a canceled
    /// visit from its lists, so the tag is what lets a repeated cancel be told apart from someone else's id.
    /// </summary>
    private string BookingId(string kind, string clientId, long id) => $"{id}.{Tag(kind, clientId, id)}";

    private string Tag(string kind, string clientId, long id)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("studio-booking-id|" + _settings.ApiKey));
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{kind}|{clientId}|{id}"));
        return Convert.ToBase64String(mac, 0, 12).Replace('+', '-').Replace('/', '_');
    }

    private bool TryBookingId(string kind, string clientId, string raw, out long id, out bool issuedToCaller)
    {
        issuedToCaller = false;
        var parts = raw.Split('.', 2);
        if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0) return false;
        issuedToCaller = parts.Length == 2
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(parts[1]), Encoding.UTF8.GetBytes(Tag(kind, clientId, id)));
        return true;
    }

    /// <summary>The write went through but its body did not match the SDK's model: the intent was carried out.</summary>
    private static bool LandedUnreadable(StudioException ex) =>
        ex.Code == "studio_unreadable_response" && ex.InnerException is ResponseDeserializationException { StatusCode: >= (HttpStatusCode)200 and < (HttpStatusCode)300 };

    /// <summary>A caller with no studio account has no bookings; Mindbody's "client does not exist" is not their concern.</summary>
    private static async Task<IReadOnlyList<T>> NoSuchClientIsNoBooking<T>(Func<Task<IReadOnlyList<T>>> read)
    {
        try { return await read(); }
        catch (StudioException ex) when (ex.Code == "ClientNotFound") { return Array.Empty<T>(); }
    }

    public async Task CancelClassBooking(string userName, string bookingId, CancellationToken ct)
    {
        var clientId = ClientKey(userName);
        if (!TryBookingId("class", clientId, bookingId, out var visitId, out var issued))
            throw new StudioException(404, "unknown_booking", "Booking not found.");
        using var cts = WriteBudget();
        var tz = await SiteZone(cts.Token);
        var today = DateOnly.FromDateTime(NowWall(tz));
        var from = today.AddDays(-30); var to = today.AddDays(365);

        var visit = (await NoSuchClientIsNoBooking(() => ClientVisits(clientId, from, to, cts.Token))).FirstOrDefault(v => v.Id == visitId && v.ClassId is not null);
        if (visit is null)
        {
            if (issued) return; // issued to this shopper and no longer listed: already canceled
            throw new StudioException(404, "unknown_booking", "Booking not found.");
        }
        if (!IsBooked(visit)) return;

        var classId = visit.ClassId!.Value;
        async Task<Visit?> Gone(CancellationToken c) =>
            (await ClientVisits(clientId, from, to, c)).Any(v => v.Id == visitId && IsBooked(v)) ? null : visit;
        await _converge.Once<Visit>($"cancel-class:{clientId}:{visitId}", Gone,
            async c =>
            {
                try
                {
                    await Call(token => _client.ClassApi.RemoveClientFromClass(new ClassReq.RemoveClientFromClassOperationRequest
                    {
                        SiteId = SiteId, Authorization = token,
                        Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)visitId, SendEmail = false },
                    }, cancellationToken: c), c);
                }
                catch (StudioException ex) when (LandedUnreadable(ex)) { }
                return await Gone(c) ?? throw new StudioException(424, "studio_cancel_unconfirmed", "The cancellation could not be confirmed. Please try again.");
            }, cts.Token);
    }

    public async Task CancelAppointmentBooking(string userName, string bookingId, CancellationToken ct)
    {
        var clientId = ClientKey(userName);
        if (!TryBookingId("appt", clientId, bookingId, out var apptId, out var issued) || apptId > int.MaxValue)
            throw new StudioException(404, "unknown_booking", "Booking not found.");
        using var cts = WriteBudget();
        var tz = await SiteZone(cts.Token);
        var today = DateOnly.FromDateTime(NowWall(tz));
        var from = today.AddDays(-30); var to = today.AddDays(365);
        var ids = new[] { (int)apptId };

        var appt = (await NoSuchClientIsNoBooking(() => ClientAppointments(clientId, from, to, ids, cts.Token)))
            .FirstOrDefault(a => a.Id == apptId && string.Equals(a.ClientId ?? clientId, clientId, StringComparison.OrdinalIgnoreCase));
        if (appt is null)
        {
            if (issued) return;
            throw new StudioException(404, "unknown_booking", "Booking not found.");
        }
        if (!IsLive(appt)) return;

        async Task<Appointment?> Gone(CancellationToken c) =>
            (await ClientAppointments(clientId, from, to, ids, c)).Any(a => a.Id == apptId && IsLive(a)) ? null : appt;
        await _converge.Once<Appointment>($"cancel-appt:{clientId}:{apptId}", Gone,
            async c =>
            {
                try
                {
                    await Call(token => _client.AppointmentApi.UpdateAppointment(new ApptReq.UpdateAppointmentOperationRequest
                    {
                        SiteId = SiteId, Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = apptId, Execute = "cancel", SendEmail = false },
                    }, cancellationToken: c), c);
                }
                catch (StudioException ex) when (LandedUnreadable(ex)) { }
                return await Gone(c) ?? throw new StudioException(424, "studio_cancel_unconfirmed", "The cancellation could not be confirmed. Please try again.");
            }, cts.Token);
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<StudioTrainerListDto> ListTrainers(CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        var truncated = new StrongBox();
        var staff = await Walk(async offset =>
        {
            var r = await Call(token => _client.StaffApi.GetStaff(new StaffReq.GetStaffOperationRequest
            {
                RequestLimit = PageSize,
                RequestOffset = offset,
                SiteId = SiteId, Authorization = token,
            }, cancellationToken: cts.Token), cts.Token);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, cts.Token, truncated);

        var trainers = staff.Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true).ToList();
        if (trainers.Count > 0 && trainers.All(s => s.Email is null && s.MobilePhone is null && s.HomePhone is null && s.WorkPhone is null && s.Address is null))
            throw new StudioException(424, "studio_staff_permission", "The studio login is not allowed to view staff contact details.");

        var dtos = trainers.OrderBy(s => s.Id).Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName,
            s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State,
            s.PostalCode, s.Country, s.Bio, s.ImageUrl)).ToList();
        return new StudioTrainerListDto(dtos, truncated.Value);
    }
}
