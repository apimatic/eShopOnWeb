using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio features on top of Mindbody. Every public method is bounded by ONE budget (reads 25 s linked to
/// the caller's abort token; writes 45 s on the budget alone, so a hang-up never cuts a write the provider
/// is already carrying out) and every write converges on its key against the provider's own record.
/// </summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxRangeDays = 31;
    private const int HorizonDays = 366;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(1);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private static readonly HashSet<string> CollectedClientFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
        "MobilePhone", "ReferredBy", "HomeLocation", "HomeLocationId",
    };

    private readonly MindbodyGateway _mb;
    private readonly KeyedConverge _converge;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioService> _logger;
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private string? _zoneId;
    private DateTimeOffset _zoneFetched;

    public StudioService(MindbodyGateway mb, KeyedConverge converge, TimeProvider clock, ILogger<StudioService> logger)
    {
        _mb = mb;
        _converge = converge;
        _clock = clock;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budgets

    private async Task<T> Read<T>(CancellationToken abort, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(abort);
        cts.CancelAfter(ReadBudget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!abort.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
    }

    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> work)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
    }

    // ------------------------------------------------------------------ time

    private async Task<(TimeZoneInfo Zone, string Id)> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _clock.GetUtcNow() - _zoneFetched < ZoneTtl) return (_zone, _zoneId!);
        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _clock.GetUtcNow() - _zoneFetched < ZoneTtl) return (_zone, _zoneId!);
            try
            {
                var siteId = int.Parse(_mb.SiteId, CultureInfo.InvariantCulture);
                // GetSites has no SiteId member on its request: the site header is sent through requestOptions.
                var sites = await _mb.Exec((token, c) => _mb.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [siteId] },
                    new RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _mb.SiteId)] },
                    c), ct);
                var id = sites.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioException(502, "The studio did not tell its time zone.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _zoneId = id;
                _zoneFetched = _clock.GetUtcNow();
            }
            catch (Exception ex) when (_zone is not null && ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not refresh the studio time zone; keeping the last known one.");
                _zoneFetched = _clock.GetUtcNow() - ZoneTtl + TimeSpan.FromMinutes(1);
            }
            catch (TimeZoneNotFoundException ex)
            {
                throw new StudioException(502, "The studio's time zone is not known to this server.", null, ex);
            }
            return (_zone!, _zoneId!);
        }
        finally
        {
            _zoneGate.Release();
        }
    }

    /// <summary>A studio-local wall clock as an instant with the zone's offset (DST gap skipped forward, overlap = first).</summary>
    private static DateTimeOffset Zoned(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>
    /// A time read from Mindbody. The studio sends class, visit and appointment times as site-local wall clocks,
    /// and the SDK binds a value without an offset with the HOST's offset, so the offset on the bound value is
    /// meaningless: only its wall clock (<see cref="DateTimeOffset.DateTime"/>) is read, as studio-local time.
    /// That keeps every answer independent of the server's own time zone.
    /// </summary>
    private static DateTimeOffset Local(DateTimeOffset value, TimeZoneInfo zone) => Zoned(value.DateTime, zone);

    /// <summary>The date part sent for Mindbody's date-only filters (noon, so no offset can move the day).</summary>
    private static DateTimeOffset DayStamp(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    /// <summary>A studio-local wall clock sent as Mindbody expects it: the wall clock itself, labelled UTC.</summary>
    private static DateTimeOffset WallStamp(DateTimeOffset local) => new(local.DateTime, TimeSpan.Zero);

    private static DateOnly TodayIn(TimeZoneInfo zone, TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);

    private static DateOnly ParseDate(string? text, string name)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"'{name}' must be a date such as 2026-12-31.");
    }

    private static (DateOnly From, DateOnly To) Range(string? from, string? to, DateOnly today, bool defaultWeek)
    {
        DateOnly f, t;
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to))
        {
            f = today;
            t = defaultWeek ? today.AddDays(7) : today;
        }
        else
        {
            f = string.IsNullOrWhiteSpace(from) ? today : ParseDate(from, "from");
            t = string.IsNullOrWhiteSpace(to) ? f.AddDays(7) : ParseDate(to, "to");
        }
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber + 1 > MaxRangeDays)
            throw new StudioException(400, $"The range can cover at most {MaxRangeDays} days.");
        return (f, t);
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken abort) =>
        Read(abort, async ct =>
        {
            var (zone, zoneId) = await ZoneAsync(ct);
            var now = _clock.GetUtcNow();
            var (f, t) = Range(from, to, TodayIn(zone, _clock), defaultWeek: true);

            const int maxPages = 20;
            var found = new List<StudioClassDto>();
            var total = 0;
            var fetched = 0;
            var truncated = false;
            for (var page = 0; ; page++)
            {
                if (page >= maxPages) { truncated = true; break; }
                var response = await _mb.Exec((token, c) => GetClassesPage(token, c, f, t, page * PageSize, shopper: true, null), ct);
                var rows = response.Classes ?? [];
                total = response.PaginationResponse?.TotalResults ?? Math.Max(total, fetched + rows.Count);
                fetched += rows.Count;
                foreach (var cls in rows)
                {
                    var dto = ToClassDto(cls, zone, now, shopper: true);
                    if (dto is null) continue;
                    var day = DateOnly.FromDateTime(dto.StartTime.DateTime);
                    if (day >= f && day <= t) found.Add(dto);
                }
                if (rows.Count < PageSize || fetched >= total) break;
            }
            var ordered = found.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
            return new StudioClassListResponse(zoneId, f, t, ordered, truncated, total);
        });

    private Task<GetClassesResponse> GetClassesPage(string token, CancellationToken ct, DateOnly from, DateOnly to,
        int offset, bool shopper, IReadOnlyList<int>? ids) =>
        _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestStartDateTime = DayStamp(from),
            RequestEndDateTime = DayStamp(to),
            RequestHideCanceledClasses = true,
            RequestSchedulingWindow = shopper ? true : null,
            RequestClassIds = ids,
            RequestLimit = PageSize,
            RequestOffset = offset,
        }, cancellationToken: ct);

    /// <summary>A class a shopper can attend: shown to clients, not cancelled, not over. The admin sees the whole timetable.</summary>
    private static StudioClassDto? ToClassDto(Class cls, TimeZoneInfo zone, DateTimeOffset now, bool shopper)
    {
        if (cls.Id is not { } id || cls.StartDateTime is not { } start || cls.EndDateTime is not { } end) return null;
        if (cls.IsCanceled == true) return null;
        if (shopper && cls.Active != true) return null;
        var s = Local(start, zone);
        var e = Local(end, zone);
        if (e <= now) return null;
        var capacity = shopper ? (cls.WebCapacity is > 0 ? cls.WebCapacity : cls.MaxCapacity) : cls.MaxCapacity;
        var booked = shopper && cls.WebCapacity is > 0 ? cls.WebBooked : cls.TotalBooked;
        var left = capacity is > 0 ? Math.Max(0, capacity.Value - (booked ?? 0)) : (int?)null;
        return new StudioClassDto(id, cls.ClassDescription?.Name, s, e, cls.Location?.Id, cls.Location?.Name,
            cls.Staff?.DisplayName ?? cls.Staff?.Name ?? cls.Staff?.FirstName,
            cls.MaxCapacity, left, left == 0, cls.IsWaitlistAvailable == true);
    }

    private async Task<(Class Class, StudioClassDto Dto)?> FindClassAsync(int classId, bool shopper, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayIn(zone, _clock);
        var response = await _mb.Exec((token, c) => GetClassesPage(token, c, today.AddDays(-1), today.AddDays(HorizonDays), 0, shopper, [classId]), ct);
        var cls = response.Classes?.FirstOrDefault(c => c.Id == classId);
        if (cls is null) return null;
        var dto = ToClassDto(cls, zone, _clock.GetUtcNow(), shopper);
        return dto is null ? null : (cls, dto);
    }

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, string? from, string? to, CancellationToken abort) =>
        Read(abort, async ct =>
        {
            if (sessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                throw new StudioException(400, "'from' and 'to' are required.");
            var (zone, zoneId) = await ZoneAsync(ct);
            var (f, t) = Range(from, to, TodayIn(zone, _clock), defaultWeek: false);

            var type = await GetAppointmentTypeAsync(sessionTypeId, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is not > 0)
                throw new StudioException(422, "The studio has not set a length for this session type.");

            var grid = await _mb.Exec((token, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
                new GetActiveSessionTimesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId],
                }, cancellationToken: c), ct);

            var times = grid.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                        ?? throw new StudioException(502, "The studio returned no session times for this session type.");
            var starts = new SortedSet<TimeOnly>();
            foreach (var text in times)
            {
                if (!TryParseTimeOfDay(text, out var tod))
                    throw new StudioException(502, "The studio returned a session time that could not be read.");
                starts.Add(tod);
            }

            var slots = new List<StudioSlotDto>();
            for (var day = f; day <= t; day = day.AddDays(1))
            {
                foreach (var tod in starts)
                {
                    var wall = day.ToDateTime(tod);
                    if (zone.IsInvalidTime(wall)) continue; // a time that does not exist on a spring-forward day
                    var start = Zoned(wall, zone);
                    slots.Add(new StudioSlotDto(start, start.AddMinutes(length.Value)));
                }
            }
            return new StudioSlotListResponse(sessionTypeId, type.Name, zoneId, f, t, slots);
        });

    private static readonly string[] TimeFormats = ["HH:mm:ss", "H:mm:ss", "HH:mm", "H:mm", "h:mm tt", "hh:mm tt", "h:mm:ss tt"];

    private static bool TryParseTimeOfDay(string? text, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (TimeOnly.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return true;
        // some grids carry a full date-time; only its time of day matters (the date is ignored by the provider)
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            time = TimeOnly.FromDateTime(dto.DateTime);
            return true;
        }
        return false;
    }

    private async Task<SessionType> GetAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        for (var page = 0; page < 5; page++)
        {
            var response = await _mb.Exec((token, c) => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = page * PageSize,
            }, cancellationToken: c), ct);
            var rows = response.SessionTypes ?? [];
            var hit = rows.FirstOrDefault(s => s.Id == sessionTypeId);
            if (hit is not null)
            {
                if (hit.Type?.Value != "Appointment")
                    throw new StudioException(400, "That session type is not a one-to-one session.");
                return hit;
            }
            if (rows.Count < PageSize) break;
        }
        throw new StudioException(400, "Unknown session type: the studio does not offer it online.");
    }

    // ------------------------------------------------------------------ clients

    private sealed record ClientRef(string Id);

    private async Task<ClientRef?> FindClientAsync(string email, CancellationToken ct)
    {
        const int maxPages = 5;
        for (var page = 0; page < maxPages; page++)
        {
            var response = await _mb.Exec((token, c) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = page * PageSize,
            }, cancellationToken: c), ct);
            var rows = response.Clients ?? [];
            var match = rows.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && c.Id is not null);
            if (match is not null) return new ClientRef(match.Id!);
            if (rows.Count < PageSize) return null;
        }
        // Never read a cap hit as "not found": that would create a second client.
        throw new StudioException(503, "The studio could not be searched completely; try again shortly.");
    }

    private static string EmailOf(string? user)
    {
        if (string.IsNullOrWhiteSpace(user)) throw new StudioException(401, "Sign in to use studio bookings.");
        return user.Trim();
    }

    /// <summary>The shopper's studio client, created once from their eShop identity on their first booking.</summary>
    private async Task<string> ResolveClientAsync(string email, StudioClientDetails? details,
        Func<CancellationToken, Task>? beforeCreate, CancellationToken ct)
    {
        var existing = await FindClientAsync(email, ct);
        if (existing is not null) return existing.Id;

        if (beforeCreate is not null) await beforeCreate(ct);
        var request = await ValidateNewClientAsync(email, details, ct);

        var client = await _converge.Once("client:" + email.ToLowerInvariant(),
            c => FindClientAsync(email, c),
            async c =>
            {
                var response = await _mb.Exec((token, cc) => _mb.Client.ClientApi.AddClient(
                    new AddClientOperationRequest { SiteId = _mb.SiteId, Authorization = token, Body = request },
                    NoRetry, cc), c);
                var id = response.Client?.Id;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioException(502, "The studio did not create the client.");
                return new ClientRef(id);
            }, ct);
        return client.Id;
    }

    private async Task<AddClientRequest> ValidateNewClientAsync(string email, StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d?.HomeLocationId is not > 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d?.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d?.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d?.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d?.HowHeard)) missing.Add("howHeard");
        if (missing.Count > 0 || d is null)
            throw new StudioException(400,
                "This is your first booking: the studio also needs " + string.Join(", ", missing) + ".", "ClientDetailsRequired");

        if (!DateOnly.TryParseExact(d.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob))
            throw new StudioException(400, "'dateOfBirth' must be a date such as 1990-04-23.");
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        if (dob >= today || dob.Year < 1900)
            throw new StudioException(400, "'dateOfBirth' is not a plausible date of birth.");

        var locations = await _mb.Exec((token, c) => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestLimit = PageSize,
        }, cancellationToken: c), ct);
        if (locations.Locations?.Any(l => l.Id == d.HomeLocationId) != true)
            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.Exec((token, c) => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
        }, cancellationToken: c), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400,
                "'howHeard' must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        var required = await _mb.Exec((token, c) => _mb.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
        }, cancellationToken: c), ct);
        var unsupported = (required.RequiredClientFields ?? []).Where(f => !CollectedClientFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422,
                "The studio requires client details this app does not collect: " + string.Join(", ", unsupported) + ".");

        var local = email.Split('@')[0];
        return new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? (local.Length > 0 ? local : "Shopper") : d.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "eShop" : d.LastName.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = DayStamp(dob),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId },
            ReactivateInactiveClient = true,
        };
    }

    // ------------------------------------------------------------------ 3a. book a class

    private static bool IsCancelled(string? status, bool? lateCancelled) =>
        lateCancelled == true || status is "Cancelled" or "LateCancelled";

    public Task<StudioBookingDto> BookClassAsync(string? user, StudioClassBookingBody body, CancellationToken abort)
    {
        var email = EmailOf(user);
        if (body is null || body.ClassId <= 0) throw new StudioException(400, "'classId' is required.");
        return Write(async ct =>
        {
            var (zone, _) = await ZoneAsync(ct);
            var clientId = await ResolveClientAsync(email, body, async c =>
            {
                // a brand-new shopper must not become a client because of a class they cannot take
                if (await FindClassAsync(body.ClassId, shopper: true, zone, c) is null)
                    throw new StudioException(404, "That class is not available to book.");
            }, ct);
            return await BookClassCoreAsync(clientId, body.ClassId, shopper: true, zone, ct);
        });
    }

    public Task<StudioBookingDto> AdminBookClassAsync(StudioAdminClassBookingBody body, CancellationToken abort)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Shopper)) throw new StudioException(400, "'shopper' is required.");
        if (body.ClassId <= 0) throw new StudioException(400, "'classId' is required.");
        var email = body.Shopper.Trim();
        return Write(async ct =>
        {
            var (zone, _) = await ZoneAsync(ct);
            var client = await FindClientAsync(email, ct)
                         ?? throw new StudioException(404, $"'{email}' is not a client of the studio yet.");
            return await BookClassCoreAsync(client.Id, body.ClassId, shopper: false, zone, ct);
        });
    }

    private Task<StudioBookingDto> BookClassCoreAsync(string clientId, int classId, bool shopper, TimeZoneInfo zone, CancellationToken ct) =>
        _converge.Once($"class:{clientId}:{classId}",
            c => FindClassBookingAsync(clientId, classId, zone, c),
            async c =>
            {
                // validated here, after the find: a repeat of a booking that already stands must succeed
                var found = await FindClassAsync(classId, shopper, zone, c)
                            ?? throw new StudioException(404, "That class is not available to book.");
                var cls = found.Class;
                var capacity = shopper && cls.WebCapacity is > 0 ? cls.WebCapacity : cls.MaxCapacity;
                var booked = shopper && cls.WebCapacity is > 0 ? cls.WebBooked : cls.TotalBooked;
                if (capacity is > 0 && (booked ?? 0) >= capacity)
                    throw new StudioException(409, "The class is full.", "ClassFull");

                var response = await _mb.Exec((token, cc) => _mb.Client.ClassApi.AddClientToClass(
                    new AddClientToClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                    }, NoRetry, cc), c);
                var visit = response.Visit;
                if (visit?.WaitlistEntryId is not null || visit?.Id is null)
                    throw new StudioException(409, "The class is full; the studio did not book a place.", "ClassFull");
                return ClassBooking(clientId, visit.Id.Value, found.Dto);
            }, ct);

    /// <summary>
    /// A class booking id names its owner and its class: <c>{clientId}-{classId}-{visitId}</c>. Mindbody forgets a
    /// cancelled visit entirely, so this is what lets a repeated cancel be told apart from somebody else's booking
    /// without storing anything: an id that names another client is refused, an id of the caller's own whose visit
    /// is gone is already cancelled. Mindbody itself refuses to cancel a visit that is not the named client's.
    /// </summary>
    private static string ClassBookingId(string clientId, int classId, long visitId) => $"{clientId}-{classId}-{visitId}";

    private static StudioBookingDto ClassBooking(string clientId, long visitId, StudioClassDto c) =>
        new(ClassBookingId(clientId, c.Id, visitId), "class", c.Name, c.StartTime, c.EndTime, c.Id, null, null, c.LocationId, "booked");

    /// <summary>The shopper's live booking in this class, found in the shopper's own visits (the key is client + class).</summary>
    private async Task<StudioBookingDto?> FindClassBookingAsync(string clientId, int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var visit = await FindVisitAsync(clientId, v => v.ClassId == classId && !IsCancelled(v.AppointmentStatus?.Value, v.LateCancelled), zone, ct);
        if (visit?.Id is not { } id) return null;

        // same body as the first booking: describe it with the class itself when the timetable still has it
        var cls = await FindClassAsync(classId, shopper: false, zone, ct);
        if (cls is not null) return ClassBooking(clientId, id, cls.Value.Dto);
        if (visit.StartDateTime is not { } start || visit.EndDateTime is not { } end) return null;
        return new StudioBookingDto(ClassBookingId(clientId, classId, id), "class", visit.Name, Local(start, zone), Local(end, zone), classId, null, null, visit.LocationId, "booked");
    }

    // ------------------------------------------------------------------ 3b. book an appointment

    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public Task<StudioBookingDto> BookAppointmentAsync(string? user, StudioAppointmentBookingBody body, CancellationToken abort)
    {
        var email = EmailOf(user);
        if (body is null || body.SessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (body.LocationId <= 0) throw new StudioException(400, "'locationId' is required.");
        if (string.IsNullOrWhiteSpace(body.StartTime) || !HasOffset.IsMatch(body.StartTime.Trim())
            || !DateTimeOffset.TryParse(body.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var requested))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with a UTC offset, e.g. 2026-12-11T09:00:00-08:00.");

        return Write(async ct =>
        {
            var (zone, _) = await ZoneAsync(ct);
            var start = TimeZoneInfo.ConvertTime(requested, zone);
            var now = _clock.GetUtcNow();
            if (start <= now) throw new StudioException(400, "'startTime' is in the past.");
            if (start > now.AddDays(HorizonDays - 1)) throw new StudioException(400, "'startTime' is too far ahead.");

            var type = await GetAppointmentTypeAsync(body.SessionTypeId, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is not > 0) throw new StudioException(422, "The studio has not set a length for this session type.");

            var clientId = await ResolveClientAsync(email, body, async c =>
            {
                await EnsureSessionTimeAsync(body.SessionTypeId, start, c); // a new shopper only becomes a client for a real slot
            }, ct);

            return await _converge.Once($"appointment:{clientId}:{body.SessionTypeId}:{start.UtcDateTime:O}",
                c => FindAppointmentByStartAsync(clientId, body.SessionTypeId, type.Name, start, zone, c),
                async c =>
                {
                    await EnsureSessionTimeAsync(body.SessionTypeId, start, c);
                    var staffId = await PickTrainerAsync(body, start, zone, c);
                    var response = await _mb.Exec((token, cc) => _mb.Client.AppointmentApi.AddAppointment(
                        new AddAppointmentOperationRequest
                        {
                            SiteId = _mb.SiteId,
                            Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = body.LocationId,
                                SessionTypeId = body.SessionTypeId,
                                StaffId = staffId,
                                StartDateTime = WallStamp(start),
                                SendEmail = false,
                            },
                        }, NoRetry, cc), c);
                    if (response.Appointment?.Id is null)
                        throw new StudioException(502, "The studio did not confirm the appointment.");
                    // answer with what the studio holds (the add response states times in another frame than the schedule does)
                    return await FindAppointmentByStartAsync(clientId, body.SessionTypeId, type.Name, start, zone, c)
                           ?? throw new StudioException(502, "The studio did not confirm the appointment.");
                }, ct);
        });
    }

    private async Task EnsureSessionTimeAsync(int sessionTypeId, DateTimeOffset start, CancellationToken ct)
    {
        var grid = await _mb.Exec((token, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: c), ct);
        var times = grid.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var tod = TimeOnly.FromDateTime(start.DateTime);
        if (!times.Any(t => TryParseTimeOfDay(t, out var p) && p == tod))
            throw new StudioException(400, "That is not a time a session of this type can start.");
    }

    private async Task<long> PickTrainerAsync(StudioAppointmentBookingBody body, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var response = await _mb.Exec((token, c) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [body.SessionTypeId],
            RequestStartDate = DayStamp(day),
            RequestEndDate = DayStamp(day),
            RequestLocationIds = [body.LocationId],
            RequestStaffIds = body.StaffId is { } s ? [s] : null,
            RequestLimit = PageSize,
        }, cancellationToken: c), ct);

        foreach (var a in response.Availabilities ?? [])
        {
            if (a.Staff?.Id is not { } staff || a.StartDateTime is not { } from) continue;
            if (a.Location?.Id is { } loc && loc != body.LocationId) continue;
            if (body.StaffId is { } wanted && wanted != staff) continue;
            var availableFrom = Local(from, zone);
            var lastStart = a.BookableEndDateTime is { } last ? Local(last, zone) : Local(a.EndDateTime ?? from, zone);
            if (start >= availableFrom && start <= lastStart) return staff;
        }
        throw new StudioException(409, body.StaffId is null
            ? "No trainer is free at that time."
            : "That trainer is not free at that time.", "NoTrainerFree");
    }

    /// <summary>An appointment booking id names its owner, like a class one: <c>{clientId}-{appointmentId}</c> (see <see cref="ClassBookingId"/>).</summary>
    private static StudioBookingDto? ToBooking(string clientId, Appointment a, string? name, TimeZoneInfo zone)
    {
        if (a.Id is not { } id || a.StartDateTime is not { } start || a.EndDateTime is not { } end) return null;
        return new StudioBookingDto($"{clientId}-{id}", "appointment", name, Local(start, zone), Local(end, zone), null,
            a.SessionTypeId, a.StaffId, a.LocationId, "booked");
    }

    private static bool IsLive(Appointment a) => a.Status?.Value is not ("Cancelled" or "LateCancelled" or "NoShow");

    private async Task<StudioBookingDto?> FindAppointmentByStartAsync(string clientId, int sessionTypeId, string? name, DateTimeOffset start,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        for (var page = 0; page < 3; page++)
        {
            var response = await _mb.Exec((token, c) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DayStamp(day),
                RequestEndDate = DayStamp(day),
                RequestLimit = PageSize,
                RequestOffset = page * PageSize,
            }, cancellationToken: c), ct);
            var rows = response.Appointments ?? [];
            foreach (var a in rows)
            {
                if (a.ClientId != clientId || a.SessionTypeId != sessionTypeId || a.StartDateTime is not { } s || !IsLive(a)) continue;
                if (Local(s, zone).UtcDateTime == start.UtcDateTime) return ToBooking(clientId, a, name, zone);
            }
            if (rows.Count < PageSize) break;
        }
        return null;
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioCancellationDto> CancelClassBookingAsync(string? user, string bookingId, CancellationToken abort)
    {
        var email = EmailOf(user);
        var parts = (bookingId ?? "").Split('-');
        if (parts.Length != 3 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var classId)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var visitId)
            || visitId > int.MaxValue)
            throw NotYourBooking();
        var ownerId = parts[0];

        return Write(async ct =>
        {
            var (zone, _) = await ZoneAsync(ct);
            var client = await FindClientAsync(email, ct);
            if (client is null || client.Id != ownerId) throw NotYourBooking();
            var done = new StudioCancellationDto(bookingId!, "class", "cancelled");

            return await _converge.Once($"cancel-class:{bookingId}",
                async c =>
                {
                    // Mindbody forgets a cancelled visit: a visit of the caller's that is gone (or shows as cancelled) is the success
                    var visit = await FindVisitAsync(client.Id, v => v.Id == visitId, zone, c);
                    return visit is null || IsCancelled(visit.AppointmentStatus?.Value, visit.LateCancelled) ? done : null;
                },
                async c =>
                {
                    await _mb.Exec((token, cc) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = classId,
                            ClientId = client.Id,
                            VisitId = (int)visitId,
                            SendEmail = false,
                        },
                    }, NoRetry, cc), c);
                    return done;
                }, ct);
        });
    }

    private static StudioException NotYourBooking() => new(404, "No such booking.", "BookingNotFound");

    /// <summary>Walks the client's visits from yesterday through the booking horizon; a cap hit is an error, never "not found".</summary>
    private async Task<Visit?> FindVisitAsync(string clientId, Func<Visit, bool> match, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayIn(zone, _clock);
        const int maxPages = 10;
        for (var page = 0; page < maxPages; page++)
        {
            var response = await _mb.Exec((token, c) => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DayStamp(today.AddDays(-1)),
                RequestEndDate = DayStamp(today.AddDays(HorizonDays)),
                RequestLimit = PageSize,
                RequestOffset = page * PageSize,
            }, cancellationToken: c), ct);
            var rows = response.Visits ?? [];
            var hit = rows.FirstOrDefault(v => v.ClientId == clientId && match(v));
            if (hit is not null) return hit;
            if (rows.Count < PageSize) return null;
        }
        throw new StudioException(503, "The studio could not be searched completely; try again shortly.");
    }

    public Task<StudioCancellationDto> CancelAppointmentBookingAsync(string? user, string bookingId, CancellationToken abort)
    {
        var email = EmailOf(user);
        var parts = (bookingId ?? "").Split('-');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var appointmentId))
            throw NotYourBooking();
        var ownerId = parts[0];

        return Write(async ct =>
        {
            var (zone, _) = await ZoneAsync(ct);
            var client = await FindClientAsync(email, ct);
            if (client is null || client.Id != ownerId) throw NotYourBooking();
            var done = new StudioCancellationDto(bookingId!, "appointment", "cancelled");

            return await _converge.Once($"cancel-appointment:{bookingId}",
                async c =>
                {
                    // the studio forgets a cancelled appointment: one of the caller's that is gone (or shows as cancelled) is the success
                    var now = await GetOwnAppointmentAsync(client.Id, appointmentId, zone, c);
                    return now is null || !IsLive(now) ? done : null;
                },
                async c =>
                {
                    await _mb.Exec((token, cc) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
                    }, NoRetry, cc), c);
                    return done;
                }, ct);
        });
    }

    private async Task<Appointment?> GetOwnAppointmentAsync(string clientId, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        if (bookingId is <= 0 or > int.MaxValue) return null;
        var today = TodayIn(zone, _clock);
        var response = await _mb.Exec((token, c) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestAppointmentIds = [(int)bookingId],
            RequestClientId = clientId,
            RequestStartDate = DayStamp(today.AddDays(-1)),
            RequestEndDate = DayStamp(today.AddDays(HorizonDays)),
            RequestLimit = PageSize,
        }, cancellationToken: c), ct);
        // a booking that is not this shopper's is indistinguishable from one that does not exist
        return response.Appointments?.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken abort) =>
        Read(abort, async ct =>
        {
            const int maxPages = 20;
            var trainers = new List<StudioTrainerDto>();
            var total = 0;
            var fetched = 0;
            var truncated = false;
            for (var page = 0; ; page++)
            {
                if (page >= maxPages) { truncated = true; break; }
                var response = await _mb.Exec((token, c) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestLimit = PageSize,
                    RequestOffset = page * PageSize,
                }, cancellationToken: c), ct);
                var rows = response.StaffMembers ?? [];
                total = response.PaginationResponse?.TotalResults ?? Math.Max(total, fetched + rows.Count);
                fetched += rows.Count;
                foreach (var s in rows)
                {
                    // staff who are neither instructors nor teachers (front desk, managers) are not trainers
                    if (s.AppointmentInstructor == false && s.ClassTeacher == false) continue;
                    trainers.Add(new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email,
                        s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                        s.Bio, s.ImageUrl, s.Active, s.AppointmentInstructor, s.ClassTeacher));
                }
                if (rows.Count < PageSize || fetched >= total) break;
            }
            return new StudioTrainerListResponse(trainers, truncated, total);
        });
}
