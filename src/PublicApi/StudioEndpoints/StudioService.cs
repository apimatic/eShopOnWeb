using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio features. Every provider call is made with the studio staff token; the shopper's identity
/// is only ever the eShop username from the JWT. Every write is settled against Mindbody's own record
/// (see <see cref="Converge"/>), so a request the mobile app sends again gets the same success.
/// </summary>
public sealed class StudioService
{
    private const string IsoFormat = "yyyy-MM-dd'T'HH:mm:ssK";
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxClassDays = 92;
    private const int MaxSlotDays = 366;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenService _tokens;
    private readonly SiteFacts _facts;
    private readonly Converge _converge;
    private readonly ILogger<StudioService> _logger;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _memory;

    public StudioService(MindbodyPublicApiClient client, StaffTokenService tokens, SiteFacts facts,
        Converge converge, ILogger<StudioService> logger, Microsoft.Extensions.Caching.Memory.IMemoryCache memory)
    {
        _client = client;
        _tokens = tokens;
        _facts = facts;
        _converge = converge;
        _logger = logger;
        _memory = memory;
    }

    private string SiteId => _tokens.SiteId;

    // ------------------------------------------------------------------ plumbing

    /// <summary>One deadline for the whole request; every SDK failure becomes a StudioException with a status and reason.</summary>
    private async Task<T> Run<T>(CancellationToken caller, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (StudioException) { throw; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time. Please try again.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (Translate(ex) is { } se)
        {
            throw se;
        }
    }

    private StudioException? Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException r:
                _logger.LogError(ex, "Unreadable studio response (HTTP {Status})", (int)r.StatusCode);
                return new StudioException(502, "The studio system returned a response that could not be processed.", ex);
            case ApiException a:
                var status = (int)a.StatusCode;
                var detail = ProviderMessage(a);
                _logger.LogWarning("Studio system answered HTTP {Status}: {Detail}", status, detail);
                if (status is 401 or 403) return new StudioException(502, "The studio system refused the request. Please try again later.", ex);
                if (status == 429) return new StudioException(503, "The studio system is busy. Please try again shortly.", ex);
                if (status is >= 400 and < 500) return new StudioException(status == 404 ? 404 : 422, detail ?? "The studio system could not carry out the request.", ex);
                return new StudioException(502, "The studio system is unavailable right now.", ex);
            case SdkTimeoutException:
                return new StudioException(504, "The studio system did not answer in time. Please try again.", ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio system could not be reached. Please try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are not usable");
                return new StudioException(502, "The studio system is not available right now.", ex);
            default:
                return null;
        }
    }

    private static string? ProviderMessage(ApiException a)
    {
        if (a is not ApiException<RawError> raw) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object
                && e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString();
        }
        catch (Exception) { }
        return null;
    }

    private Task<T> Staff<T>(Func<string, Task<T>> call, CancellationToken ct) => _tokens.WithToken(call, ct);

    private static async Task<(List<T> Items, bool Complete, int Total)> ReadAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, int maxPages = MaxPages)
    {
        var all = new List<T>();
        var offset = 0;
        for (var i = 0; i < maxPages; i++)
        {
            var (items, total) = await page(PageSize, offset);
            var n = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            offset += n;
            if (n == 0 || offset >= (total ?? 0)) return (all, true, total ?? all.Count);
        }
        return (all, false, -1);
    }

    private static string Iso(DateTimeOffset v) => v.ToString(IsoFormat, CultureInfo.InvariantCulture);

    private static DateTimeOffset DayStart(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>Mindbody treats a date-time end bound as exclusive, so a whole day ends at the next midnight.</summary>
    private static DateTimeOffset DayEnd(DateOnly d) => DayStart(d.AddDays(1));

    public static DateOnly? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"'{value}' is not a valid date; use yyyy-MM-dd.");
    }

    // ------------------------------------------------------------------ classes

    /// <summary>Shoppers are held to the online capacity; front-desk staff only to the room's real capacity.</summary>
    private static bool IsFull(Class c, bool staff = false)
    {
        var cap = staff ? c.MaxCapacity : c.WebCapacity ?? c.MaxCapacity;
        var booked = staff ? c.TotalBooked ?? 0 : c.WebBooked ?? c.TotalBooked ?? 0;
        return cap.HasValue && booked >= cap.Value && c.IsWaitlistAvailable != true;
    }

    /// <summary>The one rule for "a class a shopper can attend", used by the list and by booking.</summary>
    private static bool Offered(Class c, SiteSnapshot site) =>
        c.Id.HasValue && c.StartDateTime.HasValue && c.EndDateTime.HasValue
        && c.IsCanceled != true && c.Active == true && c.ClassDescription?.Active != false
        && c.WebCapacity != 0 && c.EndDateTime.Value.DateTime > site.Now;

    private async Task<(List<Class> Items, bool Complete, int Total)> ReadClasses(SiteSnapshot site, DateOnly from, DateOnly to,
        IReadOnlyList<int>? ids, CancellationToken ct) =>
        await ReadAll<Class>(async (limit, offset) =>
        {
            var r = await Staff(t => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId, Authorization = t,
                RequestStartDateTime = DayStart(from), RequestEndDateTime = DayEnd(to),
                RequestHideCanceledClasses = true, RequestSchedulingWindow = true,
                RequestClassIds = ids, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    private ClassDto ToDto(Class c, SiteSnapshot site)
    {
        var cap = c.WebCapacity ?? c.MaxCapacity;
        int? left = cap.HasValue ? Math.Max(0, cap.Value - (c.WebBooked ?? c.TotalBooked ?? 0)) : null;
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name,
            Iso(site.At(c.StartDateTime!.Value.DateTime)), Iso(site.At(c.EndDateTime!.Value.DateTime)),
            c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name, left);
    }

    public Task<ClassListDto> ListClasses(string? from, string? to, CancellationToken ct) => Run(ct, async t =>
    {
        var site = await _facts.GetAsync(t);
        var f = ParseDate(from) ?? site.Today;
        var e = ParseDate(to) ?? f.AddDays(7);
        if (e < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (e.DayNumber - f.DayNumber >= MaxClassDays)
            throw new StudioException(400, $"The range is too long; ask for at most {MaxClassDays} days at a time.");

        var (items, complete, total) = await ReadClasses(site, f, e, null, t);
        var list = items.Where(c => Offered(c, site) && !IsFull(c))
            .Where(c => DateOnly.FromDateTime(c.StartDateTime!.Value.DateTime) >= f && DateOnly.FromDateTime(c.StartDateTime!.Value.DateTime) <= e)
            .OrderBy(c => c.StartDateTime!.Value.DateTime).ThenBy(c => c.Id)
            .Select(c => ToDto(c, site)).ToList();
        return new ClassListDto(f.ToString("yyyy-MM-dd"), e.ToString("yyyy-MM-dd"), list, complete, total);
    });

    // ------------------------------------------------------------------ session times

    public Task<SlotListDto> ListSlots(int sessionTypeId, string? from, string? to, CancellationToken ct) => Run(ct, async t =>
    {
        var site = await _facts.GetAsync(t);
        var type = AppointmentType(site, sessionTypeId, 404);
        var f = ParseDate(from) ?? site.Today;
        var e = ParseDate(to) ?? f;
        if (e < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (e.DayNumber - f.DayNumber >= MaxSlotDays)
            throw new StudioException(400, $"The range is too long; ask for at most {MaxSlotDays} days at a time.");

        var times = await StartTimes(sessionTypeId, t);
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;
        var slots = new List<SlotDto>();
        for (var d = f; d <= e; d = d.AddDays(1))
            foreach (var tod in times)
            {
                var start = site.At(d.ToDateTime(tod));
                slots.Add(new SlotDto(Iso(start), Iso(start.AddMinutes(minutes))));
            }
        return new SlotListDto(sessionTypeId, type.Name, slots);
    });

    private static SessionType AppointmentType(SiteSnapshot site, int id, int missingStatus)
    {
        if (!site.SessionTypes.TryGetValue(id, out var type))
            throw new StudioException(missingStatus, $"There is no session type {id}.");
        if (type.Type != null && type.Type != Type1.Appointment)
            throw new StudioException(400, $"Session type {id} is not a one-to-one session type.");
        return type;
    }

    private async Task<List<TimeOnly>> StartTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await Staff(t => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId, Authorization = t, RequestSessionTypeIds = new[] { sessionTypeId },
        }, cancellationToken: ct), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? new List<string>();
        var result = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod)) result.Add(tod);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) result.Add(TimeOnly.FromDateTime(dt.DateTime));
            else throw new StudioException(502, "The studio's session times could not be read.");
        }
        return result.ToList();
    }

    // ------------------------------------------------------------------ the shopper as a studio client

    private static string ClientKey(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToLowerInvariant()));
        return "esw" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    private async Task<string?> FindClient(string key, CancellationToken ct)
    {
        var r = await Staff(t => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = SiteId, Authorization = t, RequestClientIDs = new[] { key }, RequestIncludeInactive = true,
        }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => c.Id == key)?.Id;
    }

    /// <summary>Creates the studio client once per eShop identity; later calls just find it.</summary>
    private Task<string> EnsureClient(string username, ClientProfile? p, SiteSnapshot site, CancellationToken ct)
    {
        var key = ClientKey(username);
        return _converge.Once("client:" + key,
            c => FindClient(key, c),
            async c =>
            {
                var req = ValidateProfile(username, p, site);
                var r = await Staff(t => _client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = SiteId, Authorization = t, Body = req with { NewId = key },
                }, NoRetry, c), c);
                _logger.LogInformation("Studio client {ClientId} created", key);
                return r.Client?.Id ?? key;
            }, ct);
    }

    private static AddClientRequest ValidateProfile(string username, ClientProfile? p, SiteSnapshot site)
    {
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need("firstName", p?.FirstName); Need("lastName", p?.LastName);
        Need("streetAddress", p?.StreetAddress); Need("city", p?.City); Need("state", p?.State);
        Need("postalCode", p?.PostalCode); Need("mobilePhone", p?.MobilePhone); Need("referralSource", p?.ReferralSource);
        if (p?.DateOfBirth == null) missing.Add("dateOfBirth");
        if (p?.HomeLocationId == null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(400, "This is the shopper's first booking, so the studio needs: " + string.Join(", ", missing) + ".");

        if (!site.Locations.ContainsKey(p!.HomeLocationId!.Value))
            throw new StudioException(400, $"homeLocationId {p.HomeLocationId} is not one of the studio's locations ("
                + string.Join(", ", site.Locations.Select(l => $"{l.Key} {l.Value.Name}")) + ").");
        var referral = site.ReferralTypes.FirstOrDefault(r => string.Equals(r, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, "referralSource must be one of: " + string.Join(", ", site.ReferralTypes) + ".");
        if (p.DateOfBirth!.Value > site.Today) throw new StudioException(400, "dateOfBirth cannot be in the future.");

        var email = !string.IsNullOrWhiteSpace(p.Email) ? p.Email!.Trim() : username.Contains('@') ? username.Trim() : null;
        if (email == null) throw new StudioException(400, "email is needed because the account name is not an e-mail address.");

        return new AddClientRequest
        {
            FirstName = p.FirstName!.Trim(), LastName = p.LastName!.Trim(), Email = email,
            AddressLine1 = p.StreetAddress!.Trim(), City = p.City!.Trim(), State = p.State!.Trim(), PostalCode = p.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(p.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = p.MobilePhone!.Trim(), ReferredBy = referral,
            HomeLocation = new Location { Id = p.HomeLocationId },
        };
    }

    // ------------------------------------------------------------------ class bookings

    private static bool IsCancelled(AppointmentStatus? s) => s != null && (s == AppointmentStatus.Cancelled || s == AppointmentStatus.LateCancelled);

    private async Task<Class> LoadClass(SiteSnapshot site, int classId, CancellationToken ct)
    {
        var (items, _, _) = await ReadClasses(site, site.Today.AddDays(-1), site.Today.AddDays(MaxSlotDays), new[] { classId }, ct);
        return items.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, $"Class {classId} is not on the studio's timetable.");
    }

    private async Task<Visit?> FindVisit(string clientId, DateOnly from, DateOnly to, Func<Visit, bool> match, CancellationToken ct)
    {
        var (visits, complete, _) = await ReadAll<Visit>(async (limit, offset) =>
        {
            var r = await Staff(t => _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = SiteId, Authorization = t, RequestClientId = clientId,
                RequestStartDate = DayStart(from), RequestEndDate = DayEnd(to), RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        var hit = visits.FirstOrDefault(match);
        if (hit == null && !complete) throw new StudioException(503, "The booking could not be checked right now. Please try again.");
        return hit;
    }

    /// <summary>Books a place in a class. <paramref name="admin"/> books any class on the timetable; a shopper only one the list offers.</summary>
    public Task<ClassBookingDto> BookClass(string username, ClientProfile? profile, int classId, bool admin, CancellationToken ct) =>
        Run(ct, async t =>
        {
            var site = await _facts.GetAsync(t);
            var clientId = await EnsureClient(username, profile, site, t);
            var cls = await LoadClass(site, classId, t);
            var day = DateOnly.FromDateTime(cls.StartDateTime!.Value.DateTime);

            Task<ClassBookingDto> Dto(long visitId) => Task.FromResult(new ClassBookingDto(visitId.ToString(CultureInfo.InvariantCulture),
                classId, cls.ClassDescription?.Name, Iso(site.At(cls.StartDateTime!.Value.DateTime)), Iso(site.At(cls.EndDateTime!.Value.DateTime)), clientId));

            async Task<ClassBookingDto?> Find(CancellationToken c)
            {
                var v = await FindVisit(clientId, day, day, v => v.ClassId == classId && v.Id.HasValue && !IsCancelled(v.AppointmentStatus), c);
                return v == null ? null : await Dto(v.Id!.Value);
            }

            var done = await _converge.Once($"book:{clientId}:{classId}", Find, async c =>
            {
                if (cls.IsCanceled == true) throw new StudioException(409, "This class has been cancelled.");
                if (cls.EndDateTime!.Value.DateTime <= site.Now) throw new StudioException(409, "This class has already finished.");
                if (!admin && !Offered(cls, site)) throw new StudioException(404, $"Class {classId} is not open for booking.");
                if (IsFull(cls, admin)) throw new StudioException(409, "This class is full.");
                var r = await Staff(tk => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = SiteId, Authorization = tk,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                }, NoRetry, c), c);
                if (r.Visit?.Id is { } id) return await Dto(id);
                return await Find(c) ?? throw new StudioException(409, "The studio did not confirm the booking.");
            }, t);
            _logger.LogInformation("Class {ClassId} booked for studio client {ClientId} (visit {Visit})", classId, clientId, done.BookingId);
            return done;
        });

    private static readonly object Done = new();

    /// <summary>
    /// Cancels something that belongs to the caller. Mindbody drops a cancelled visit from its lists, so a
    /// repeated cancel could not otherwise be told from an id that never was the caller's: what this app
    /// confirmed cancelled is remembered per client for a week (written only after the provider confirmed).
    /// </summary>
    private async Task<CancelDto> CancelOnce<T>(string kind, string clientKey, string bookingId,
        Func<CancellationToken, Task<T?>> mine, Func<T, bool> gone, Func<T, CancellationToken, Task> remove, CancellationToken ct)
        where T : class
    {
        var mark = $"studio-cancelled:{kind}:{clientKey}:{bookingId}";
        void Mark() => _memory.Set(mark, true, TimeSpan.FromDays(7));
        StudioException NotYours() => new(404, "There is no such booking for you.");

        await _converge.Once($"cancel-{kind}:{clientKey}:{bookingId}", async c =>
        {
            if (_memory.TryGetValue(mark, out _)) return Done;
            var v = await mine(c) ?? throw NotYours();
            if (!gone(v)) return null;
            Mark();
            return Done;
        }, async c =>
        {
            var v = await mine(c) ?? throw NotYours();
            try
            {
                await remove(v, c);
            }
            catch (SdkException)
            {
                // refused or dropped: only a booking that is still there means it did not happen
                var again = await mine(c);
                if (again != null && !gone(again)) throw;
            }
            Mark();
            return Done;
        }, ct);
        _logger.LogInformation("Booking {Booking} ({Kind}) cancelled for studio client {ClientId}", bookingId, kind, clientKey);
        return new CancelDto(bookingId, "Cancelled");
    }

    public Task<CancelDto> CancelClassBooking(string username, string bookingId, CancellationToken ct) => Run(ct, async t =>
    {
        if (!long.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var visitId) || visitId > int.MaxValue)
            throw new StudioException(404, "There is no such booking.");
        var site = await _facts.GetAsync(t);
        var key = ClientKey(username);
        if (await FindClient(key, t) == null) throw new StudioException(404, "There is no such booking for you.");

        return await CancelOnce<Visit>("class", key, bookingId,
            c => FindVisit(key, site.Today.AddDays(-30), site.Today.AddDays(365), v => v.Id == visitId, c),
            v => IsCancelled(v.AppointmentStatus),
            (v, c) => Staff(tk => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = SiteId, Authorization = tk,
                Body = new RemoveClientFromClassRequest { ClassId = v.ClassId ?? 0, ClientId = key, VisitId = (int)visitId, SendEmail = false },
            }, NoRetry, c), c), t);
    });

    // ------------------------------------------------------------------ appointment bookings

    public Task<AppointmentBookingDto> BookAppointment(string username, BookAppointmentRequest req, CancellationToken ct) => Run(ct, async t =>
    {
        var site = await _facts.GetAsync(t);
        if (req.StartTime == null) throw new StudioException(400, "startTime is required.");
        var type = AppointmentType(site, req.SessionTypeId, 400);
        if (req.LocationId is { } lid && !site.Locations.ContainsKey(lid))
            throw new StudioException(400, $"locationId {lid} is not one of the studio's locations.");

        var wall = TimeZoneInfo.ConvertTime(req.StartTime.Value, site.Zone).DateTime;
        var start = site.At(wall);
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;
        var end = start.AddMinutes(minutes);

        var clientId = await EnsureClient(username, req, site, t);
        var day = DateOnly.FromDateTime(wall);
        var key = $"esw-{clientId}-{req.SessionTypeId}-{start.UtcDateTime:yyyyMMddHHmm}";

        AppointmentBookingDto Dto(Appointment a) => new(a.Id!.Value.ToString(CultureInfo.InvariantCulture), req.SessionTypeId,
            Iso(start), Iso(end), a.LocationId ?? req.LocationId, a.StaffId, clientId);

        async Task<AppointmentBookingDto?> Find(CancellationToken c)
        {
            var (list, complete, _) = await ReadAll<Appointment>(async (limit, offset) =>
            {
                var r = await Staff(tk => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = SiteId, Authorization = tk, RequestClientId = clientId,
                    RequestStartDate = DayStart(day), RequestEndDate = DayEnd(day), RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), c);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            });
            var hit = list.FirstOrDefault(a => a.SessionTypeId == req.SessionTypeId && a.StartDateTime.HasValue && a.StartDateTime.Value.DateTime == wall && a.Id.HasValue && !(a.Status != null && (a.Status == Status.Cancelled || a.Status == Status.LateCancelled)));
            if (hit == null && !complete) throw new StudioException(503, "The booking could not be checked right now. Please try again.");
            return hit == null ? null : Dto(hit);
        }

        var done = await _converge.Once("appt:" + key, Find, async c =>
        {
            if (start.UtcDateTime <= DateTimeOffset.UtcNow) throw new StudioException(409, "That time has already passed.");
            var times = await StartTimes(req.SessionTypeId, c);
            if (!times.Contains(TimeOnly.FromDateTime(wall)))
                throw new StudioException(400, "The studio does not start this session at that time.");

            var r = await Staff(tk => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId, Authorization = tk, RequestSessionTypeIds = new[] { req.SessionTypeId },
                RequestStartDate = DayStart(day), RequestEndDate = DayEnd(day),
                RequestLocationIds = req.LocationId is { } l ? new[] { l } : null,
                RequestStaffIds = req.StaffId is { } s ? new[] { s } : null,
                RequestLimit = 200,
            }, cancellationToken: c), c);
            var pick = (r.Availabilities ?? new List<Availability>())
                .Where(a => a.Staff?.Id != null && a.StartDateTime.HasValue
                    && a.StartDateTime.Value.DateTime <= wall
                    && (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime >= wall)
                .OrderBy(a => a.Staff!.Id).FirstOrDefault()
                ?? throw new StudioException(409, "No trainer is free at that time.");

            var created = await Staff(tk => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = SiteId, Authorization = tk,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId, LocationId = pick.Location?.Id ?? req.LocationId ?? 0,
                    SessionTypeId = req.SessionTypeId, StaffId = pick.Staff!.Id, StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                    PartnerExternalId = key, SendEmail = false,
                },
            }, NoRetry, c), c);
            if (created.Appointment?.Id != null) return Dto(created.Appointment);
            return await Find(c) ?? throw new StudioException(409, "The studio did not confirm the booking.");
        }, t);
        _logger.LogInformation("Appointment {Appointment} booked for studio client {ClientId}", done.BookingId, clientId);
        return done;
    });

    public Task<CancelDto> CancelAppointmentBooking(string username, string bookingId, CancellationToken ct) => Run(ct, async t =>
    {
        if (!long.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id > int.MaxValue)
            throw new StudioException(404, "There is no such booking.");
        var site = await _facts.GetAsync(t);
        var key = ClientKey(username);
        if (await FindClient(key, t) == null) throw new StudioException(404, "There is no such booking for you.");

        async Task<Appointment?> Mine(CancellationToken c)
        {
            var (list, complete, _) = await ReadAll<Appointment>(async (limit, offset) =>
            {
                var r = await Staff(tk => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = SiteId, Authorization = tk, RequestClientId = key, RequestAppointmentIds = new[] { (int)id },
                    RequestStartDate = DayStart(site.Today.AddDays(-30)), RequestEndDate = DayEnd(site.Today.AddDays(365)),
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), c);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            });
            var hit = list.FirstOrDefault(a => a.Id == id);
            if (hit == null && !complete) throw new StudioException(503, "The booking could not be checked right now. Please try again.");
            return hit;
        }

        static bool Gone(Appointment a) => a.Status != null && (a.Status == Status.Cancelled || a.Status == Status.LateCancelled);

        return await CancelOnce<Appointment>("appointment", key, bookingId, Mine, Gone,
            (a, c) => Staff(tk => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = SiteId, Authorization = tk,
                Body = new UpdateAppointmentRequest { AppointmentId = id, Execute = "cancel", SendEmail = false },
            }, NoRetry, c), c), t);
    });

    // ------------------------------------------------------------------ trainers

    public Task<TrainerListDto> ListTrainers(CancellationToken ct) => Run(ct, async t =>
    {
        var (items, complete, total) = await ReadAll<Staff>(async (limit, offset) =>
        {
            var r = await Staff(tk => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId, Authorization = tk, RequestIncludeInactive = true, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: t), t);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var list = items.OrderBy(s => s.LastName).ThenBy(s => s.FirstName)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active, s.ClassTeacher,
                s.AppointmentInstructor)).ToList();
        return new TrainerListDto(list, complete, total);
    });
}
