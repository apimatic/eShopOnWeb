using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio bookings on top of Mindbody. Every Mindbody write is settled against Mindbody's own record
/// (see <see cref="Converge"/>), so a repeated or dropped request ends in one record and the same success.
/// </summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 100;
    public const int MaxClassRangeDays = 366;
    public const int MaxSlotRangeDays = 3660;

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly StaffTokenProvider _tokens;
    private readonly Converge _converge;
    private readonly ReferenceCache _cache;
    private readonly CancelledBookings _cancelled;
    private readonly TimeProvider _time;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyPublicApiClient client, MindbodySettings settings, StaffTokenProvider tokens,
        Converge converge, ReferenceCache cache, CancelledBookings cancelled, TimeProvider time, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _client = client;
        _settings = settings;
        _tokens = tokens;
        _converge = converge;
        _cache = cache;
        _cancelled = cancelled;
        _time = time;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs one studio operation, turning every Mindbody failure into a status and a reason.</summary>
    public async Task<T> Run<T>(Func<Task<T>> work, bool write)
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, write);
        }
    }

    private StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException<RawError> api:
            {
                var (code, message) = ReadProviderError(api.Error);
                _logger.LogWarning("Mindbody {Method} refused with {Status} {Code}", api.Method, (int)api.StatusCode, code);
                var status = (int)api.StatusCode;
                if (status is 401 or 403) return new StudioException(502, "The studio rejected this app's credentials.", ex);
                if (status == 429) return new StudioException(503, "The studio is busy. Try again shortly.", ex);
                if (status is >= 400 and < 500)
                {
                    return write
                        ? new StudioException(409, string.IsNullOrWhiteSpace(message) ? "The studio could not carry out the request." : message!, ex)
                        : new StudioException(502, "The studio could not answer this request.", ex);
                }
                return new StudioException(502, "The studio is not available right now.", ex);
            }
            case ApiException<MindbodyPublicApi.Errors.IssueTokenError>:
                return new StudioException(503, "The studio's staff credentials are not working right now.", ex);
            case ResponseDeserializationException rde:
                _logger.LogWarning("Mindbody answered {Status} with an unreadable body ({Target})", (int)rde.StatusCode, rde.TargetType.Name);
                return new StudioException(502, "The studio sent an answer this app could not read.", ex);
            case SdkTimeoutException:
                return new StudioException(504, "The studio did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio could not be reached.", ex);
            case AuthSchemeException:
                return new StudioException(503, "The studio credentials are not configured.", ex);
            default:
                _logger.LogError(ex, "Unexpected studio failure");
                return new StudioException(500, "Unexpected error while talking to the studio.", ex);
        }
    }

    private static (string? Code, string? Message) ReadProviderError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e)
                && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) ? c.ToString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    /// <summary>Calls Mindbody with the staff token; a refused token is replaced once and the call repeated.</summary>
    private async Task<T> Staff<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode is 401)
        {
            token = await _tokens.ReissueAsync(token, ct);
            return await call(token);
        }
    }

    private static async Task<(List<T> Items, bool Complete)> ReadAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page)
    {
        var all = new List<T>();
        for (var i = 0; i < MaxPages; i++)
        {
            var offset = i * PageSize;
            var (items, total) = await page(offset, PageSize);
            var n = items?.Count ?? 0;
            if (n > 0) all.AddRange(items!);
            if (n == 0 || (total.HasValue ? offset + n >= total.Value : n < PageSize)) return (all, true);
        }
        return (all, false);
    }

    private static void RequireComplete(bool complete)
    {
        if (!complete) throw new StudioException(503, "The studio's records are too large to check right now.");
    }

    // ------------------------------------------------------------------ reference data

    private Task<SiteClock> GetClock(CancellationToken ct) => _cache.GetAsync("site-clock", async () =>
    {
        var response = await Staff(t => _client.SiteApi.GetSites(new GetSitesOperationRequest { Authorization = t }, new MindbodyPublicApi.Core.RequestOptions
        {
            // the SDK's GetSites record has no SiteId member, yet Mindbody answers 401 without the header
            Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _settings.SiteId) },
        }, ct), ct);
        var site = response.Sites?.FirstOrDefault(s => s.Id.ToString() == _settings.SiteId) ?? response.Sites?.FirstOrDefault();
        var id = site?.TimeZone;
        if (string.IsNullOrWhiteSpace(id)) throw new StudioException(503, "The studio's time zone is not known.");
        TimeZoneInfo? zone = null;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
                zone = TimeZoneInfo.FindSystemTimeZoneById(win);
        }
        if (zone is null) throw new StudioException(503, "The studio's time zone could not be resolved.");
        return new SiteClock(zone, _time);
    });

    private Task<IReadOnlyList<Location>> GetLocations(CancellationToken ct) => _cache.GetAsync("locations", async () =>
    {
        var (items, complete) = await ReadAll<Location>(async (o, l) =>
        {
            var r = await Staff(t => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _settings.SiteId!, Authorization = t, RequestLimit = l, RequestOffset = o }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        RequireComplete(complete);
        return (IReadOnlyList<Location>)items;
    });

    private Task<IReadOnlyList<SessionType>> GetSessionTypes(CancellationToken ct) => _cache.GetAsync("session-types", async () =>
    {
        var (items, complete) = await ReadAll<SessionType>(async (o, l) =>
        {
            var r = await Staff(t => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = _settings.SiteId!, Authorization = t, RequestLimit = l, RequestOffset = o }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        RequireComplete(complete);
        return (IReadOnlyList<SessionType>)items;
    });

    private Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct) => _cache.GetAsync("referral-types", async () =>
    {
        var r = await Staff(t => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = _settings.SiteId!, Authorization = t }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? new List<string>());
    });

    private Task<IReadOnlyList<string>> GetRequiredFields(CancellationToken ct) => _cache.GetAsync("required-fields", async () =>
    {
        var r = await Staff(t => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        { SiteId = _settings.SiteId!, Authorization = t }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? new List<string>());
    });

    // ------------------------------------------------------------------ dates

    private static DateOnly ParseDay(string? text, SiteClock clock, string name)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, clock.Zone).DateTime);
        throw new StudioException(400, $"'{name}' must be a date (yyyy-MM-dd) or an ISO-8601 date-time.");
    }

    // ------------------------------------------------------------------ 1. classes

    private static bool IsFull(Class c)
        => (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max)
           || (c.WebCapacity is int wc && wc > 0 && c.WebBooked is int wb && wb >= wc);

    private static int? SpotsLeft(Class c)
    {
        int? left = null;
        if (c.MaxCapacity is int max && c.TotalBooked is int b) left = Math.Max(0, max - b);
        if (c.WebCapacity is int wc && wc > 0 && c.WebBooked is int wb)
            left = left is null ? Math.Max(0, wc - wb) : Math.Min(left.Value, Math.Max(0, wc - wb));
        return left;
    }

    private async Task<(List<Class> Items, bool Complete)> ReadClasses(SiteClock clock, DateOnly from, DateOnly to, IReadOnlyList<int>? classIds,
        bool schedulingWindow, CancellationToken ct, bool requireComplete = true)
    {
        var (items, complete) = await ReadAll<Class>(async (o, l) =>
        {
            var r = await Staff(t => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = t,
                RequestStartDateTime = clock.DayStart(from),
                RequestEndDateTime = clock.DayStart(to),
                RequestClassIds = classIds,
                RequestHideCanceledClasses = classIds is null ? true : null,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestLimit = l,
                RequestOffset = o,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
        if (requireComplete) RequireComplete(complete);
        return (items, complete);
    }

    public Task<ClassListResult> ListClasses(string? fromText, string? toText, CancellationToken ct) => Run(async () =>
    {
        var clock = await GetClock(ct);
        var from = fromText is null ? clock.Today : ParseDay(fromText, clock, "from");
        var to = toText is null ? (fromText is null ? clock.Today.AddDays(7) : from.AddDays(7)) : ParseDay(toText, clock, "to");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxClassRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");

        var windowStart = clock.DayStart(from);
        var windowEnd = clock.DayStart(to.AddDays(1));
        var now = clock.Now;
        // Mindbody compares dates only, so ask for a day either side and cut by instant here.
        var (classes, complete) = await ReadClasses(clock, from.AddDays(-1), to.AddDays(1), null, true, ct, requireComplete: false);

        var list = classes
            .Where(c => c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null)
            .Select(c => (Class: c, Start: clock.FromSiteLocal(c.StartDateTime!.Value), End: clock.FromSiteLocal(c.EndDateTime!.Value)))
            .Where(x => x.Class.IsCanceled != true && x.Class.Active != false && !IsFull(x.Class)
                        && x.Start > now && x.Start >= windowStart && x.Start < windowEnd)
            .OrderBy(x => x.Start)
            .Select(x => new StudioClassDto(x.Class.Id!.Value, x.Class.ClassDescription?.Name, x.Class.ClassDescription?.Description,
                clock.Out(x.Start), clock.Out(x.End), x.Class.Location?.Id, x.Class.Location?.Name,
                TrainerName(x.Class.Staff), SpotsLeft(x.Class)))
            .ToList();
        return new ClassListResult(list, complete);
    }, false);

    private static string? TrainerName(Staff? s)
        => s is null ? null : !string.IsNullOrWhiteSpace(s.DisplayName) ? s.DisplayName
            : !string.IsNullOrWhiteSpace(s.FirstName) ? s.FirstName : s.Name;

    // ------------------------------------------------------------------ 2. session times

    public Task<SlotListResult> ListSlots(int? sessionTypeId, string? fromText, string? toText, CancellationToken ct) => Run(async () =>
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(fromText) || string.IsNullOrWhiteSpace(toText))
            throw new StudioException(400, "'from' and 'to' are required.");
        var clock = await GetClock(ct);
        var from = ParseDay(fromText, clock, "from");
        var to = ParseDay(toText, clock, "to");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");

        var type = (await GetSessionTypes(ct)).FirstOrDefault(s => s.Id == sessionTypeId)
                   ?? throw new StudioException(404, "The studio offers no session type with that id.");
        if (type.DefaultTimeLength is not int minutes || minutes <= 0)
            throw new StudioException(404, "That session type cannot be booked as a one-to-one session.");

        var response = await Staff(t => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = t,
            RequestSessionTypeIds = new[] { sessionTypeId.Value },
        }, cancellationToken: ct), ct);

        var times = new List<TimeOnly>();
        foreach (var text in response.SessionTypeActiveSessionTimes?.Where(s => s.SessionTypeId == sessionTypeId)
                     .SelectMany(s => s.ActiveSessionTimes ?? new List<string>()) ?? Enumerable.Empty<string>())
        {
            if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod)) times.Add(tod);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var full)) times.Add(TimeOnly.FromDateTime(full.DateTime));
            else throw new StudioException(502, "The studio sent session times this app could not read.");
        }
        times.Sort();

        var now = clock.Now;
        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in times.Distinct())
            {
                var start = clock.FromSiteLocal(day.ToDateTime(tod));
                if (start <= now) continue;
                slots.Add(new StudioSlotDto(clock.Out(start), clock.Out(start.AddMinutes(minutes))));
            }
        }
        return new SlotListResult(sessionTypeId.Value, slots, true);
    }, false);

    // ------------------------------------------------------------------ client resolution

    private async Task<ApplicationUser> GetUser(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName)) throw new StudioException(401, "Sign in first.");
        return await _users.FindByNameAsync(userName) ?? throw new StudioException(404, "Unknown user.");
    }

    /// <summary>The studio client id for an eShop user: derived from the immutable Identity user id.</summary>
    private static string ClientKey(ApplicationUser user)
    {
        var id = Regex.Replace(user.Id, "[^A-Za-z0-9]", "");
        if (id.Length > 32) id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id)))[..32];
        return "ESW" + id;
    }

    private async Task<string?> FindClientId(string key, CancellationToken ct)
    {
        var r = await Staff(t => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = t,
            RequestClientIDs = new[] { key },
            RequestIncludeInactive = true,
        }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> EnsureClient(ApplicationUser user, StudioProfile profile, CancellationToken ct)
    {
        var key = ClientKey(user);
        return await _converge.Once<string>(key, c => FindClientId(key, c), async c =>
        {
            var request = await BuildNewClient(user, key, profile, c);
            var response = await Staff(t => _client.ClientApi.AddClient(new AddClientOperationRequest
            { SiteId = _settings.SiteId!, Authorization = t, Body = request }, cancellationToken: c), c);
            if (!string.Equals(response.Status, "Success", StringComparison.OrdinalIgnoreCase) && response.Client?.Id is null)
                throw new StudioException(409, "The studio could not create your client profile.");
            return response.Client?.Id ?? key;
        }, ct);
    }

    private async Task<AddClientRequest> BuildNewClient(ApplicationUser user, string key, StudioProfile p, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(p.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(p.LastName));
        Need("homeLocationId", p.HomeLocationId is not null);
        Need("addressLine1", !string.IsNullOrWhiteSpace(p.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(p.City));
        Need("state", !string.IsNullOrWhiteSpace(p.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(p.PostalCode));
        Need("birthDate", p.BirthDate is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(p.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(p.ReferredBy));
        if (missing.Count > 0)
            throw new StudioException(422, "You are not a studio client yet. Your first booking needs: " + string.Join(", ", missing) + ".");

        var location = (await GetLocations(ct)).FirstOrDefault(l => l.Id == p.HomeLocationId)
                       ?? throw new StudioException(422, "homeLocationId is not one of the studio's locations.");
        var referral = (await GetReferralTypes(ct)).FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
                       ?? throw new StudioException(422, "referredBy is not one the studio accepts: " + string.Join(", ", await GetReferralTypes(ct)) + ".");

        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy",
            "HomeLocation",
        };
        if (!string.IsNullOrWhiteSpace(user.Email)) supplied.Add("Email");
        var unmet = (await GetRequiredFields(ct)).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unmet) + ", which this app cannot collect.");

        return new AddClientRequest
        {
            NewId = key,
            FirstName = p.FirstName!.Trim(),
            LastName = p.LastName!.Trim(),
            Email = user.Email,
            AddressLine1 = p.AddressLine1!.Trim(),
            City = p.City!.Trim(),
            State = p.State!.Trim(),
            PostalCode = p.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(DateTime.SpecifyKind(p.BirthDate!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero),
            MobilePhone = p.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = location.Id },
        };
    }

    // ------------------------------------------------------------------ schedule helpers

    private static bool IsCancelled(VisitWithWaitlistInfo v)
        => v.LateCancelled == true || v.AppointmentStatus == AppointmentStatus.Cancelled || v.AppointmentStatus == AppointmentStatus.LateCancelled;

    private static bool IsCancelled(Appointment a) => a.Status == Status.Cancelled || a.Status == Status.LateCancelled;

    private async Task<List<VisitWithWaitlistInfo>> ClientSchedule(SiteClock clock, string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (items, complete) = await ReadAll<VisitWithWaitlistInfo>(async (o, l) =>
        {
            var r = await Staff(t => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = clock.DayStart(from),
                RequestEndDate = clock.DayStart(to),
                RequestLimit = l,
                RequestOffset = o,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        RequireComplete(complete);
        return items;
    }

    private async Task<List<Appointment>> ClientAppointments(SiteClock clock, string clientId, DateOnly from, DateOnly to,
        IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var (items, complete) = await ReadAll<Appointment>(async (o, l) =>
        {
            var r = await Staff(t => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = t,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = clock.DayStart(from),
                RequestEndDate = clock.DayStart(to),
                RequestLimit = l,
                RequestOffset = o,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        RequireComplete(complete);
        return items;
    }

    /// <summary>Class times come as the studio's wall clock, appointment times as UTC (both without an offset on the wire).</summary>
    private static bool Overlaps(SiteClock clock, DateTimeOffset start, DateTimeOffset end, DateTimeOffset? otherStart, DateTimeOffset? otherEnd, bool otherIsAppointment)
    {
        if (otherStart is null || otherEnd is null) return false;
        var s = otherIsAppointment ? SiteClock.FromUtcWire(otherStart.Value) : clock.FromSiteLocal(otherStart.Value);
        var e = otherIsAppointment ? SiteClock.FromUtcWire(otherEnd.Value) : clock.FromSiteLocal(otherEnd.Value);
        return s < end && e > start;
    }

    // ------------------------------------------------------------------ 3a. book a class

    private Task<Class?> FindClass(SiteClock clock, int classId, bool schedulingWindow, CancellationToken ct)
        => FindClassCore(clock, classId, schedulingWindow, ct);

    private async Task<Class?> FindClassCore(SiteClock clock, int classId, bool schedulingWindow, CancellationToken ct)
    {
        var today = clock.Today;
        var (list, _) = await ReadClasses(clock, today.AddDays(-1), today.AddDays(MaxClassRangeDays), new[] { classId }, schedulingWindow, ct);
        return list.FirstOrDefault(c => c.Id == classId);
    }

    public Task<ClassBookingResult> BookClass(string? userName, ClassBookingRequest request, CancellationToken ct) => Run(async () =>
    {
        if (request.ClassId is null) throw new StudioException(400, "'classId' is required.");
        var user = await GetUser(userName);
        var clock = await GetClock(ct);
        var cls = await FindClass(clock, request.ClassId.Value, true, ct)
                  ?? throw new StudioException(404, "There is no such class open for booking.");
        var clientId = await EnsureClient(user, request, ct);
        return await BookClassCore(clock, clientId, cls, ct);
    }, true);

    public Task<ClassBookingResult> AdminBookClass(AdminClassBookingRequest request, CancellationToken ct) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' is required.");
        if (request.ClassId is null) throw new StudioException(400, "'classId' is required.");
        var user = await _users.FindByNameAsync(request.Shopper) ?? throw new StudioException(404, "There is no such shopper.");
        var clientId = await FindClientId(ClientKey(user), ct)
                       ?? throw new StudioException(409, "That shopper has no studio profile yet. They create it with their first booking.");
        var clock = await GetClock(ct);
        var cls = await FindClass(clock, request.ClassId.Value, false, ct)
                  ?? throw new StudioException(404, "There is no such class in the timetable.");
        return await BookClassCore(clock, clientId, cls, ct);
    }, true);

    private async Task<ClassBookingResult> BookClassCore(SiteClock clock, string clientId, Class cls, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = clock.FromSiteLocal(cls.StartDateTime!.Value);
        var end = clock.FromSiteLocal(cls.EndDateTime!.Value);
        var day = DateOnly.FromDateTime(clock.ToSiteWallClock(start));
        List<VisitWithWaitlistInfo> visits = new();

        ClassBookingResult Result(long id) => new(id, classId, cls.ClassDescription?.Name, clock.Out(start), clock.Out(end));

        return await _converge.Once<ClassBookingResult>($"class:{clientId}:{classId}",
            async c =>
            {
                visits = await ClientSchedule(clock, clientId, day, day.AddDays(1), c);
                var mine = visits.FirstOrDefault(v => v.ClassId == classId && !IsCancelled(v) && v.WaitlistInfo?.WaitlistId is null && v.Id is not null);
                return mine is null ? null : Result(mine.Id!.Value);
            },
            async c =>
            {
                if (cls.IsCanceled == true || cls.Active == false) throw new StudioException(409, "That class is cancelled.");
                if (start <= clock.Now) throw new StudioException(409, "That class has already started.");
                if (IsFull(cls)) throw new StudioException(409, "That class is full.");
                if (visits.Any(v => !IsCancelled(v) && v.ClassId != classId && Overlaps(clock, start, end, v.StartDateTime, v.EndDateTime, v.AppointmentId > 0)))
                    throw new StudioException(409, "You already have a booking at that time.");

                var r = await Staff(t => _client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = _settings.SiteId!,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, cancellationToken: c), c);
                if (r.Visit?.WaitlistEntryId is not null)
                    throw new StudioException(409, "That class is full.");
                if (r.Visit?.Id is not long id) throw new StudioException(502, "The studio did not confirm the booking.");
                return Result(id);
            }, ct);
    }

    // ------------------------------------------------------------------ 3b. book an appointment

    public Task<AppointmentBookingResult> BookAppointment(string? userName, AppointmentBookingRequest request, CancellationToken ct) => Run(async () =>
    {
        if (request.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (request.LocationId is null) throw new StudioException(400, "'locationId' is required.");
        if (request.StartTime is null) throw new StudioException(400, "'startTime' is required (ISO-8601 with offset).");
        var user = await GetUser(userName);
        var clock = await GetClock(ct);

        var type = (await GetSessionTypes(ct)).FirstOrDefault(s => s.Id == request.SessionTypeId)
                   ?? throw new StudioException(404, "The studio offers no session type with that id.");
        if (type.DefaultTimeLength is not int minutes || minutes <= 0)
            throw new StudioException(404, "That session type cannot be booked as a one-to-one session.");
        if ((await GetLocations(ct)).All(l => l.Id != request.LocationId))
            throw new StudioException(404, "The studio has no location with that id.");

        var wall = clock.ToSiteWallClock(request.StartTime.Value);
        var start = clock.FromSiteLocal(wall);
        var end = start.AddMinutes(minutes);
        var day = DateOnly.FromDateTime(wall);
        var sessionTypeId = request.SessionTypeId.Value;
        var locationId = request.LocationId.Value;

        var clientId = await EnsureClient(user, request, ct);
        var key = "esw-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{clientId}|{sessionTypeId}|{locationId}|{start.UtcDateTime:yyyyMMddTHHmm}")))[..32].ToLowerInvariant();

        AppointmentBookingResult Result(long id) => new(id, sessionTypeId, locationId, clock.Out(start), clock.Out(end));

        return await _converge.Once<AppointmentBookingResult>(key,
            async c =>
            {
                var mine = (await ClientAppointments(clock, clientId, day, day.AddDays(1), null, c))
                    .FirstOrDefault(a => !IsCancelled(a) && a.Id is not null
                                         && (a.PartnerExternalId == key
                                             || (a.SessionTypeId == sessionTypeId && a.LocationId == locationId && a.StartDateTime is not null
                                                 && SiteClock.FromUtcWire(a.StartDateTime.Value) == start)));
                return mine is null ? null : Result(mine.Id!.Value);
            },
            async c =>
            {
                if (start <= clock.Now) throw new StudioException(409, "That time has already passed.");

                var visits = await ClientSchedule(clock, clientId, day, day.AddDays(1), c);
                if (visits.Any(v => !IsCancelled(v) && Overlaps(clock, start, end, v.StartDateTime, v.EndDateTime, v.AppointmentId > 0)))
                    throw new StudioException(409, "You already have a booking at that time.");

                var (availabilities, complete) = await ReadAll<Availability>(async (o, l) =>
                {
                    var r = await Staff(t => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                    {
                        SiteId = _settings.SiteId!,
                        Authorization = t,
                        RequestSessionTypeIds = new[] { sessionTypeId },
                        RequestLocationIds = new[] { locationId },
                        RequestStartDate = clock.DayStart(day),
                        RequestEndDate = clock.DayStart(day),
                        RequestIncludeResourceAvailability = type.ResourceRequired == true ? true : null,
                        RequestLimit = l,
                        RequestOffset = o,
                    }, cancellationToken: c), c);
                    return (r.Availabilities, r.PaginationResponse?.TotalResults);
                });
                RequireComplete(complete);

                var candidates = availabilities
                    .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null && a.EndDateTime is not null)
                    .Where(a => clock.FromSiteLocal(a.StartDateTime!.Value) <= start
                                // BookableEndDateTime is the last time a session may START; the window itself may end before the session does
                                && (a.BookableEndDateTime is not null
                                    ? start <= clock.FromSiteLocal(a.BookableEndDateTime.Value)
                                    : end <= clock.FromSiteLocal(a.EndDateTime!.Value)))
                    .OrderBy(a => a.Staff!.Id)
                    .ToList();
                if (candidates.Count == 0) throw new StudioException(409, "No trainer is free at that time.");

                // Bookings are retried on the next trainer when one is double-booked meanwhile.
                StudioException? last = null;
                foreach (var cand in candidates)
                {
                    try
                    {
                        var resources = cand.ResourceAvailabilities?
                            .Where(x => x.ResourceId is not null && (x.StartDateTime is null || x.EndDateTime is null
                                || (clock.FromSiteLocal(x.StartDateTime.Value) <= start && end <= clock.FromSiteLocal(x.EndDateTime.Value))))
                            .Select(x => x.ResourceId!.Value).Take(1).ToList();
                        if (type.ResourceRequired == true && (resources is null || resources.Count == 0)) continue;
                        var r = await Staff(t => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = _settings.SiteId!,
                            Authorization = t,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = locationId,
                                SessionTypeId = sessionTypeId,
                                StaffId = cand.Staff!.Id,
                                StartDateTime = start,
                                EndDateTime = end,
                                ResourceIds = type.ResourceRequired == true ? resources : null,
                                PartnerExternalId = key,
                            },
                        }, cancellationToken: c), c);
                        if (r.Appointment?.Id is not long id) throw new StudioException(502, "The studio did not confirm the booking.");
                        return Result(id);
                    }
                    catch (ApiException<RawError> ex) when ((int)ex.StatusCode is >= 400 and < 500 && (int)ex.StatusCode != 401 && candidates.Count > 1)
                    {
                        last = Translate(ex, true);
                        if (await FindExisting() is { } landed) return landed;
                    }
                }
                throw last ?? new StudioException(409, "No trainer is free at that time.");

                async Task<AppointmentBookingResult?> FindExisting()
                {
                    var found = (await ClientAppointments(clock, clientId, day, day.AddDays(1), null, c))
                        .FirstOrDefault(a => !IsCancelled(a) && a.Id is not null && a.PartnerExternalId == key);
                    return found is null ? null : Result(found.Id!.Value);
                }
            }, ct);
    }, true);

    // ------------------------------------------------------------------ 4. cancel

    private async Task<string> ExistingClient(string? userName, CancellationToken ct)
    {
        var user = await GetUser(userName);
        return await FindClientId(ClientKey(user), ct) ?? throw new StudioException(404, "There is no such booking.");
    }

    public Task<object> CancelClassBooking(string? userName, long bookingId, CancellationToken ct) => Run<object>(async () =>
    {
        var clientId = await ExistingClient(userName, ct);
        var clock = await GetClock(ct);
        var today = clock.Today;
        var done = new { bookingId, cancelled = true };
        VisitWithWaitlistInfo? target = null;

        return await _converge.Once<object>($"cancel-class:{clientId}:{bookingId}",
            async c =>
            {
                var upcoming = await ClientSchedule(clock, clientId, today.AddDays(-1), today.AddDays(MaxClassRangeDays), c);
                var mine = upcoming.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null);
                if (mine is not null)
                {
                    if (IsCancelled(mine)) return done;
                    if (mine.StartDateTime is null || clock.FromSiteLocal(mine.StartDateTime.Value) <= clock.Now)
                        throw new StudioException(409, "That class has already started.");
                    target = mine;
                    return null;
                }
                // Not upcoming any more: a cancellation this app already carried out is the success of an earlier attempt.
                if (_cancelled.Has($"class:{clientId}:{bookingId}")) return done;
                var (visits, _) = await ReadAll<Visit>(async (o, l) =>
                {
                    var r = await Staff(t => _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
                    {
                        SiteId = _settings.SiteId!,
                        Authorization = t,
                        RequestClientId = clientId,
                        RequestStartDate = clock.DayStart(today.AddDays(-30)),
                        RequestEndDate = clock.DayStart(today.AddDays(MaxClassRangeDays)),
                        RequestLimit = l,
                        RequestOffset = o,
                    }, cancellationToken: c), c);
                    return (r.Visits, r.PaginationResponse?.TotalResults);
                });
                var past = visits.FirstOrDefault(v => v.Id == bookingId);
                if (past is null) throw new StudioException(404, "There is no such booking.");
                if (past.LateCancelled == true || past.AppointmentStatus == AppointmentStatus.Cancelled || past.AppointmentStatus == AppointmentStatus.LateCancelled)
                    return done;
                throw new StudioException(409, "That booking can no longer be cancelled.");
            },
            async c =>
            {
                try
                {
                    await Staff(t => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _settings.SiteId!,
                        Authorization = t,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = target!.ClassId!.Value,
                            ClientId = clientId,
                            VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                        },
                    }, cancellationToken: c), c);
                }
                catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
                {
                    // Mindbody carried it out; only the echo of the class was unreadable.
                    _logger.LogWarning("RemoveClientFromClass succeeded with an unreadable body");
                }
                _cancelled.Add($"class:{clientId}:{bookingId}");
                return done;
            }, ct);
    }, true);

    public Task<object> CancelAppointmentBooking(string? userName, long bookingId, CancellationToken ct) => Run<object>(async () =>
    {
        var clientId = await ExistingClient(userName, ct);
        var clock = await GetClock(ct);
        var today = clock.Today;
        var done = new { bookingId, cancelled = true };
        if (bookingId is < 1 or > int.MaxValue) throw new StudioException(404, "There is no such booking.");

        return await _converge.Once<object>($"cancel-appt:{clientId}:{bookingId}",
            async c =>
            {
                var mine = (await ClientAppointments(clock, clientId, today.AddDays(-30), today.AddDays(MaxClassRangeDays), new[] { (int)bookingId }, c))
                    .FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
                // Mindbody hides a cancelled appointment, so a cancellation this app carried out is remembered.
                if (mine is null) return _cancelled.Has($"appt:{clientId}:{bookingId}") ? done : throw new StudioException(404, "There is no such booking.");
                if (IsCancelled(mine)) return done;
                if (mine.StartDateTime is null || SiteClock.FromUtcWire(mine.StartDateTime.Value) <= clock.Now)
                    throw new StudioException(409, "That appointment has already started.");
                return null;
            },
            async c =>
            {
                try
                {
                    await Staff(t => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _settings.SiteId!,
                        Authorization = t,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, cancellationToken: c), c);
                }
                catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
                {
                    _logger.LogWarning("UpdateAppointment succeeded with an unreadable body");
                }
                _cancelled.Add($"appt:{clientId}:{bookingId}");
                return done;
            }, ct);
    }, true);

    // ------------------------------------------------------------------ 5. trainers

    public Task<TrainerListResult> ListTrainers(CancellationToken ct) => Run(async () =>
    {
        var (staff, complete) = await ReadAll<Staff>(async (o, l) =>
        {
            var r = await Staff(t => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            { SiteId = _settings.SiteId!, Authorization = t, RequestLimit = l, RequestOffset = o }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var list = staff.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Bio, s.ImageUrl,
            s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
            s.ClassTeacher, s.AppointmentInstructor, s.IsMale, s.EmploymentStart, s.EmploymentEnd, s.EmpId)).ToList();
        if (list.Count > 0 && list.All(t => t.Email is null && t.MobilePhone is null && t.HomePhone is null && t.WorkPhone is null && t.Address is null))
            _logger.LogWarning("Mindbody returned no contact details for any trainer: the staff user may lack the permission to view them.");
        return new TrainerListResult(list, complete);
    }, false);
}
