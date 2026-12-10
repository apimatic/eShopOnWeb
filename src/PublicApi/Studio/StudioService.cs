using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio features on top of Mindbody. Every ownership and role rule lives here: Mindbody only sees one staff identity.</summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxSlotDays = 366;
    private const int LookupDays = 400;
    private const int DefaultSessionMinutes = 60;

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _site;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, SiteClock site, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _site = site;
        _logger = logger;
    }

    private string SiteId => _gw.SiteId;

    // The studio drops a cancelled class visit from the client's list, so a repeated cancel (the app re-sends when it
    // gets no answer) can no longer see it. This hint remembers recent cancels by (client, booking) for repeats only; it
    // never grants access to anything: ownership is still the caller's own client key.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _cancelled = new();

    private void RememberCancelled(string kind, string clientId, long bookingId)
    {
        var now = _site.UtcNow;
        _cancelled[$"{kind}:{clientId}:{bookingId}"] = now;
        if (_cancelled.Count > 5000)
            foreach (var kv in _cancelled.Where(kv => now - kv.Value > TimeSpan.FromDays(2)).ToList())
                _cancelled.TryRemove(kv.Key, out _);
    }

    private bool WasCancelled(string kind, string clientId, long bookingId) =>
        _cancelled.TryGetValue($"{kind}:{clientId}:{bookingId}", out var at) && _site.UtcNow - at < TimeSpan.FromDays(2);

    // ------------------------------------------------------------------ 1. classes

    public async Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken abort)
    {
        using var budget = MindbodyGateway.NewBudget(abort);
        var ct = budget.Token;
        var zone = await _site.ZoneAsync(ct);
        var today = await _site.TodayAsync(ct);

        var fromDay = ParseDay(from, "from");
        var toDay = ParseDay(to, "to");
        if (fromDay == null && toDay == null) { fromDay = today; toDay = today.AddDays(7); }
        else if (fromDay == null) fromDay = today;
        else if (toDay == null) toDay = fromDay.Value.AddDays(7);
        if (toDay < fromDay) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var online = await OnlineProgramIdsAsync(ct);
        var (classes, truncated) = await Walk(async offset =>
        {
            var r = await _gw.Call((auth, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestStartDateTime = SiteClock.ForMindbody(fromDay.Value.ToDateTime(TimeOnly.MinValue)),
                RequestEndDateTime = SiteClock.ForMindbody(toDay.Value.ToDateTime(TimeOnly.MinValue)),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

        var now = _site.UtcNow;
        var list = classes
            .Where(c => Bookable(c, online, zone, now, requireOnlineProgram: true))
            .Where(c => { var d = DateOnly.FromDateTime(SiteClock.Wall(c.StartDateTime!.Value)); return d >= fromDay && d <= toDay; })
            .OrderBy(c => SiteClock.Wall(c.StartDateTime!.Value))
            .Select(c => ToDto(c, zone))
            .ToList();
        return new ClassListResponse(fromDay.Value.ToString("yyyy-MM-dd"), toDay.Value.ToString("yyyy-MM-dd"), list, truncated);
    }

    private static bool Bookable(MindbodyPublicApi.Models.Class c, HashSet<int> online, TimeZoneInfo zone, DateTimeOffset now,
        bool requireOnlineProgram)
    {
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) return false;
        if (c.IsCanceled == true || c.Active == false || c.ClassDescription?.Active == false) return false;
        if (requireOnlineProgram)
        {
            var program = c.ClassDescription?.Program?.Id;
            if (program == null || !online.Contains(program.Value)) return false;
        }
        if (SiteClock.At(c.StartDateTime.Value, zone) <= now) return false; // already started
        return !Full(c, requireOnlineProgram);
    }

    private static bool Full(MindbodyPublicApi.Models.Class c, bool online)
    {
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked >= c.MaxCapacity) return true;
        if (online && c.WebCapacity.HasValue && c.WebBooked.HasValue && c.WebBooked >= c.WebCapacity) return true;
        return false;
    }

    private static ClassDto ToDto(MindbodyPublicApi.Models.Class c, TimeZoneInfo zone)
    {
        int? left = c.MaxCapacity.HasValue && c.TotalBooked.HasValue ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null;
        // Only the trainer's public name: staff contact details are for front-desk operators.
        var trainer = c.Staff?.DisplayName ?? c.Staff?.Name ?? c.Staff?.FirstName;
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Program?.Name, c.Location?.Id,
            c.Location?.Name, trainer, SiteClock.Iso(SiteClock.At(c.StartDateTime!.Value, zone)),
            SiteClock.Iso(SiteClock.At(c.EndDateTime!.Value, zone)), left);
    }

    private async Task<HashSet<int>> OnlineProgramIdsAsync(CancellationToken ct)
    {
        var (programs, _) = await Walk(async offset =>
        {
            var r = await _gw.Call((auth, c) => _gw.Client.SiteApi.GetPrograms(new GetProgramsOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestOnlineOnly = true,
                // Courses/enrollments are booked as a whole course, not as a place in a class.
                RequestScheduleType = MindbodyPublicApi.Models.Enums.RequestScheduleType.Class,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Programs, r.PaginationResponse?.TotalResults);
        });
        return programs.Where(p => p.Id != null).Select(p => p.Id!.Value).ToHashSet();
    }

    /// <summary>One class by id, wherever it sits in the timetable (the call needs a date window).</summary>
    private async Task<MindbodyPublicApi.Models.Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var today = await _site.TodayAsync(ct);
        var r = await _gw.Call((auth, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = SiteId,
            Authorization = auth,
            RequestClassIds = [classId],
            RequestStartDateTime = SiteClock.ForMindbody(today.AddDays(-1).ToDateTime(TimeOnly.MinValue)),
            RequestEndDateTime = SiteClock.ForMindbody(today.AddDays(LookupDays).ToDateTime(TimeOnly.MinValue)),
            RequestLimit = PageSize
        }, cancellationToken: c), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    // ------------------------------------------------------------------ 2. session times

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken abort)
    {
        if (sessionTypeId == null || sessionTypeId <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        var fromDay = ParseDay(from, "from") ?? throw StudioException.BadRequest("'from' is required.");
        var toDay = ParseDay(to, "to") ?? throw StudioException.BadRequest("'to' is required.");
        if (toDay < fromDay) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (toDay.DayNumber - fromDay.DayNumber + 1 > MaxSlotDays)
            throw StudioException.BadRequest($"The range may span at most {MaxSlotDays} days.");

        using var budget = MindbodyGateway.NewBudget(abort);
        var ct = budget.Token;
        var zone = await _site.ZoneAsync(ct);
        var type = await FindSessionTypeAsync(sessionTypeId.Value, ct)
                   ?? throw StudioException.NotFound($"Session type {sessionTypeId} does not exist.");
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? DefaultSessionMinutes;

        var times = await _gw.Call((auth, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestSessionTypeIds = [sessionTypeId.Value]
            }, cancellationToken: c), ct);

        // Per-session-type list is complete and unpaged; fall back to the top-level list.
        var raw = times.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? times.ActiveSessionTimes ?? [];
        var starts = raw.Select(ParseTimeOfDay).Where(t => t != null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var now = _site.UtcNow;
        var slots = new List<SlotDto>();
        for (var day = fromDay; day <= toDay; day = day.AddDays(1))
        {
            foreach (var t in starts)
            {
                var wall = day.ToDateTime(t);
                var start = SiteClock.At(wall, zone);
                if (start <= now) continue;
                var end = SiteClock.At(wall.AddMinutes(minutes), zone);
                slots.Add(new SlotDto(SiteClock.Iso(start), SiteClock.Iso(end)));
            }
        }
        return new SlotListResponse(sessionTypeId.Value, fromDay.ToString("yyyy-MM-dd"), toDay.ToString("yyyy-MM-dd"), slots, false);
    }

    private async Task<SessionType?> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        var (types, truncated) = await Walk(async offset =>
        {
            var r = await _gw.Call((auth, c) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        var found = types.FirstOrDefault(t => t.Id == id);
        if (found == null && truncated)
            throw new StudioException(503, "The studio's session types could not be read completely. Please try again.");
        return found;
    }

    private static TimeOnly? ParseTimeOfDay(string s)
    {
        if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t)) return t;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)) return TimeOnly.FromDateTime(d);
        return null;
    }

    // ------------------------------------------------------------------ studio client

    /// <summary>The studio client's own id, derived from the eShop identity: stable, alphanumeric, unique per shopper.</summary>
    public static string ClientKey(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "eshop" + Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    private async Task<string?> FindClientAsync(string key, CancellationToken ct)
    {
        var r = await _gw.Call((auth, c) => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = SiteId,
            Authorization = auth,
            RequestClientIDs = [key],
            RequestIncludeInactive = true
        }, cancellationToken: c), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>The shopper's studio client, created once (with the first-booking details) if there is none yet.</summary>
    private async Task<string> EnsureClientAsync(string userName, NewClientDetails details, CancellationToken ct)
    {
        var key = ClientKey(userName);
        if (await FindClientAsync(key, ct) is { } existing) return existing;

        var create = await PrepareCreateAsync(userName, key, details, ct);
        return await _gw.Converge("client:" + key,
            async c => await FindClientAsync(key, c),
            async c =>
            {
                try
                {
                    var r = await _gw.Call((auth, cc) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = auth,
                        Body = create
                    }, cancellationToken: cc), c);
                    // PartialSuccess still created the client: never call AddClient again for it.
                    if (!string.IsNullOrEmpty(r.Client?.Id)) return r.Client!.Id!;
                    var reason = r.Errors?.FirstOrDefault()?.Message;
                    throw StudioException.BadRequest(reason ?? "The studio could not create the client.");
                }
                catch (StudioException ex) when (ex.StatusCode == 400 && ex.Message.Contains("exist", StringComparison.OrdinalIgnoreCase))
                {
                    throw StudioException.Conflict("A client with these details already exists at the studio. Please ask the front desk to link your account.");
                }
            }, ct);
    }

    private async Task<AddClientRequest> PrepareCreateAsync(string userName, string key, NewClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId == null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("This is your first booking: the studio also needs " + string.Join(", ", missing) + ".");

        var birth = ParseDay(d.BirthDate, "birthDate")!.Value;
        if (birth > DateOnly.FromDateTime(_site.UtcNow.UtcDateTime))
            throw StudioException.BadRequest("'birthDate' must be in the past.");

        var locations = await _gw.Call((auth, c) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
        {
            SiteId = SiteId,
            Authorization = auth,
            RequestLimit = PageSize
        }, cancellationToken: c), ct);
        if (locations.Locations?.Any(l => l.Id == d.HomeLocationId) != true)
        {
            var ids = string.Join(", ", locations.Locations?.Select(l => $"{l.Id} ({l.Name})") ?? []);
            throw StudioException.BadRequest($"Unknown homeLocationId {d.HomeLocationId}. Studio locations: {ids}.");
        }

        var referrals = await _gw.Call((auth, c) => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = auth }, cancellationToken: c), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw StudioException.BadRequest("Unknown referredBy. Choose one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        // Anything else the studio requires that we cannot know is reported, not guessed.
        var required = await _gw.Call((auth, c) => _gw.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = auth }, cancellationToken: c), ct);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation", "HomeLocationId"
        };
        var unknown = required.RequiredClientFields?.Where(f => !known.Contains(f)).ToList() ?? [];
        if (unknown.Count > 0)
            throw StudioException.BadRequest("The studio also requires " + string.Join(", ", unknown) + ", which this app cannot collect. Please ask the front desk to register you.");

        var (first, last) = Names(userName, d);
        return new AddClientRequest
        {
            FirstName = first,
            LastName = last,
            NewId = key,
            Email = userName.Contains('@') ? userName.Trim() : null,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = SiteClock.ForMindbody(birth.ToDateTime(TimeOnly.MinValue)),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new MindbodyPublicApi.Models.Location { Id = d.HomeLocationId }
        };
    }

    private static (string First, string Last) Names(string userName, NewClientDetails d)
    {
        var local = userName.Split('@')[0];
        var parts = local.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(d.FirstName) ? d.FirstName.Trim() : Cap(parts.FirstOrDefault() ?? local);
        var last = !string.IsNullOrWhiteSpace(d.LastName) ? d.LastName.Trim()
            : parts.Length > 1 ? string.Join(' ', parts.Skip(1).Select(Cap)) : "Shopper";
        return (first, last);
    }

    // ------------------------------------------------------------------ 3. book

    public async Task<BookingResponse> BookClassAsync(string userName, ClassBookingRequest req)
    {
        if (req.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
        using var budget = MindbodyGateway.NewBudget(CancellationToken.None); // a write: the caller hanging up must not cut it
        return await BookClassCoreAsync(userName, req.ClassId, req, createClient: true, adminBooking: false, budget.Token);
    }

    public async Task<BookingResponse> AdminBookClassAsync(AdminClassBookingRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
        if (req.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
        using var budget = MindbodyGateway.NewBudget(CancellationToken.None);
        return await BookClassCoreAsync(req.Shopper.Trim(), req.ClassId, new NewClientDetails(), createClient: false, adminBooking: true, budget.Token);
    }

    private async Task<BookingResponse> BookClassCoreAsync(string userName, int classId, NewClientDetails details,
        bool createClient, bool adminBooking, CancellationToken ct)
    {
        string clientId;
        if (createClient) clientId = await EnsureClientAsync(userName, details, ct);
        else
            clientId = await FindClientAsync(ClientKey(userName), ct)
                       ?? throw StudioException.NotFound($"'{userName}' is not a client of the studio yet; they must make their first booking themselves.");

        var zone = await _site.ZoneAsync(ct);
        var cls = await FindClassAsync(classId, ct);
        if (cls?.StartDateTime == null) throw StudioException.NotFound($"Class {classId} was not found in the timetable.");

        // Already booked (a repeat): that is the success, whatever state the class is in now.
        var existing = await FindClassVisitAsync(clientId, cls, ct);
        if (existing != null) return ClassBooking(existing, cls, zone);

        if (cls.IsCanceled == true || cls.Active == false) throw StudioException.Conflict("This class has been cancelled.");
        if (SiteClock.At(cls.StartDateTime.Value, zone) <= _site.UtcNow) throw StudioException.BadRequest("This class has already started.");
        if (!adminBooking)
        {
            var online = await OnlineProgramIdsAsync(ct);
            var program = cls.ClassDescription?.Program?.Id;
            if (program == null || !online.Contains(program.Value) || cls.ClassDescription?.Active == false)
                throw StudioException.NotFound($"Class {classId} is not open for booking.");
        }
        if (Full(cls, online: !adminBooking)) throw StudioException.Conflict("This class is full.");

        var visit = await _gw.Converge($"class:{clientId}:{classId}",
            c => FindClassVisitAsync(clientId, cls, c),
            async c =>
            {
                var r = await _gw.Call((auth, cc) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = auth,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = true }
                }, cancellationToken: cc), c);
                var v = r.Visit;
                if (v?.WaitlistEntryId != null || v?.Id == null)
                    throw StudioException.Conflict("This class is full.");
                return new Visit
                {
                    Id = v.Id, ClassId = v.ClassId ?? classId, ClientId = clientId,
                    StartDateTime = v.StartDateTime, EndDateTime = v.EndDateTime
                };
            }, ct);
        return ClassBooking(visit, cls, zone);
    }

    private async Task<Visit?> FindClassVisitAsync(string clientId, MindbodyPublicApi.Models.Class cls, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(SiteClock.Wall(cls.StartDateTime!.Value));
        var (visits, truncated) = await Walk(async offset =>
        {
            var r = await _gw.Call((auth, c) => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.ForMindbody(day.AddDays(-1).ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = SiteClock.ForMindbody(day.AddDays(1).ToDateTime(TimeOnly.MinValue)),
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        var found = visits.FirstOrDefault(v => v.ClassId == cls.Id && IsActive(v));
        if (found == null && truncated) throw new StudioException(503, "The studio's bookings could not be read completely. Please try again.");
        return found;
    }

    private static bool IsActive(Visit v) =>
        v.LateCancelled != true && v.AppointmentStatus?.Value is not ("Cancelled" or "LateCancelled") && v.Action?.Value != "Removed";

    private static BookingResponse ClassBooking(Visit v, MindbodyPublicApi.Models.Class cls, TimeZoneInfo zone) =>
        new(v.Id!.Value.ToString(CultureInfo.InvariantCulture), "class", cls.Id, null,
            SiteClock.Iso(SiteClock.At(cls.StartDateTime!.Value, zone)), SiteClock.Iso(SiteClock.At(cls.EndDateTime!.Value, zone)), "booked");

    // ---- appointment booking

    public async Task<BookingResponse> BookAppointmentAsync(string userName, AppointmentBookingRequest req)
    {
        if (req.SessionTypeId <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (req.LocationId <= 0) throw StudioException.BadRequest("'locationId' is required.");
        var requested = ParseInstant(req.StartTime, "startTime");

        using var budget = MindbodyGateway.NewBudget(CancellationToken.None);
        var ct = budget.Token;
        var zone = await _site.ZoneAsync(ct);
        var wallStart = TimeZoneInfo.ConvertTime(requested, zone).DateTime;
        if (requested <= _site.UtcNow) throw StudioException.BadRequest("'startTime' must be in the future.");

        var clientId = await EnsureClientAsync(userName, req, ct);
        var type = await FindSessionTypeAsync(req.SessionTypeId, ct)
                   ?? throw StudioException.NotFound($"Session type {req.SessionTypeId} does not exist.");
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? DefaultSessionMinutes;

        var existing = await FindAppointmentAsync(clientId, req.SessionTypeId, wallStart, ct);
        if (existing != null) return AppointmentBooking(existing.Id!.Value, req.SessionTypeId, requested, minutes, zone);

        // The time must lie inside something the studio offers at that location.
        var day = DateOnly.FromDateTime(wallStart);
        var (offers, _) = await Walk(async offset =>
        {
            var r = await _gw.Call((auth, c) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestSessionTypeIds = [req.SessionTypeId],
                RequestLocationIds = [req.LocationId],
                RequestStartDate = SiteClock.ForMindbody(day.ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = SiteClock.ForMindbody(SiteClock.EndOfDay(day)),
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
        var fitting = offers
            .Where(a => a.StartDateTime != null && (a.LocationId() == null || a.LocationId() == req.LocationId))
            .Where(a => SiteClock.Wall(a.StartDateTime!.Value) <= wallStart)
            .Where(a => wallStart <= SiteClock.Wall(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime!.Value))
            .Where(a => req.StaffId == null || a.Staff?.Id == req.StaffId)
            .Where(a => a.Staff?.Id != null)
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (fitting == null)
            throw StudioException.Conflict("No trainer is available for that session type, location and time.");
        var staffId = fitting.Staff!.Id!.Value;

        var appt = await _gw.Converge($"appt:{clientId}:{req.SessionTypeId}:{requested.UtcTicks}",
            c => FindAppointmentAsync(clientId, req.SessionTypeId, wallStart, c),
            async c =>
            {
                var r = await _gw.Call((auth, cc) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = auth,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = req.LocationId,
                        SessionTypeId = req.SessionTypeId,
                        StaffId = staffId,
                        StartDateTime = SiteClock.ForMindbody(wallStart),
                        EndDateTime = SiteClock.ForMindbody(wallStart.AddMinutes(minutes)),
                        SendEmail = true
                    }
                }, cancellationToken: cc), c);
                return r.Appointment is { Id: not null } a
                    ? a
                    : throw new StudioException(502, "The studio system did not confirm the appointment.");
            }, ct);
        // The studio's own echo of the time is not reliable (the add call answers in another zone), so answer with what was booked.
        return AppointmentBooking(appt.Id!.Value, req.SessionTypeId, requested, minutes, zone);
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime wallStart, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wallStart);
        var (appts, truncated) = await Walk(async offset =>
        {
            var r = await _gw.Call((auth, c) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.ForMindbody(day.ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = SiteClock.ForMindbody(SiteClock.EndOfDay(day)),
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        var found = appts.FirstOrDefault(a => a.ClientId == clientId && a.SessionTypeId == sessionTypeId
            && a.StartDateTime != null && SiteClock.Wall(a.StartDateTime.Value) == wallStart && IsActive(a));
        if (found == null && truncated) throw new StudioException(503, "The studio's bookings could not be read completely. Please try again.");
        return found;
    }

    private static bool IsActive(Appointment a) => a.Status?.Value is not ("Cancelled" or "LateCancelled");

    private static BookingResponse AppointmentBooking(long id, int sessionTypeId, DateTimeOffset start, int minutes, TimeZoneInfo zone)
    {
        var wall = TimeZoneInfo.ConvertTime(start, zone).DateTime;
        return new BookingResponse(id.ToString(CultureInfo.InvariantCulture), "appointment", null, sessionTypeId,
            SiteClock.Iso(SiteClock.At(wall, zone)), SiteClock.Iso(SiteClock.At(wall.AddMinutes(minutes), zone)), "booked");
    }

    // ------------------------------------------------------------------ 4. cancel

    public async Task<CancelResponse> CancelClassBookingAsync(string userName, long bookingId)
    {
        using var budget = MindbodyGateway.NewBudget(CancellationToken.None);
        var ct = budget.Token;
        var zone = await _site.ZoneAsync(ct);
        // Only the caller's own studio client is ever searched: someone else's booking id is "not found".
        var clientId = await FindClientAsync(ClientKey(userName), ct) ?? throw NoBooking(bookingId);
        var today = await _site.TodayAsync(ct);

        async Task<Visit?> Find(CancellationToken c)
        {
            var (visits, truncated) = await Walk(async offset =>
            {
                var r = await _gw.Call((auth, cc) => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestStartDate = SiteClock.ForMindbody(today.AddDays(-30).ToDateTime(TimeOnly.MinValue)),
                    RequestEndDate = SiteClock.ForMindbody(today.AddDays(LookupDays).ToDateTime(TimeOnly.MinValue)),
                    RequestLimit = PageSize,
                    RequestOffset = offset
                }, cancellationToken: cc), c);
                return (r.Visits, r.PaginationResponse?.TotalResults);
            });
            var found = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId != null);
            if (found == null && truncated) throw new StudioException(503, "The studio's bookings could not be read completely. Please try again.");
            return found;
        }

        var visit = await Find(ct);
        if (visit == null)
            return WasCancelled("class", clientId, bookingId)
                ? new CancelResponse(bookingId.ToString(CultureInfo.InvariantCulture), "cancelled")
                : throw NoBooking(bookingId);
        if (!IsActive(visit)) return new CancelResponse(bookingId.ToString(CultureInfo.InvariantCulture), "cancelled");
        if (visit.StartDateTime != null && SiteClock.At(visit.StartDateTime.Value, zone) <= _site.UtcNow)
            throw StudioException.BadRequest("This class has already started and can no longer be cancelled.");

        // Converge: cancelled is cancelled. The find after a failed write answers with what the studio holds.
        await _gw.Converge($"cancel-class:{clientId}:{bookingId}",
            // the studio drops a cancelled visit from the list: gone (or marked cancelled) is done
            async c => (await Find(c)) is not { } v || !IsActive(v) ? new object() : null,
            async c =>
            {
                await _gw.Call((auth, cc) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = auth,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = visit.ClassId!.Value,
                        ClientId = clientId,
                        VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                        SendEmail = true
                    }
                }, cancellationToken: cc), c);
                return new object();
            }, ct);
        RememberCancelled("class", clientId, bookingId);
        return new CancelResponse(bookingId.ToString(CultureInfo.InvariantCulture), "cancelled");
    }

    public async Task<CancelResponse> CancelAppointmentBookingAsync(string userName, long bookingId)
    {
        using var budget = MindbodyGateway.NewBudget(CancellationToken.None);
        var ct = budget.Token;
        var zone = await _site.ZoneAsync(ct);
        var clientId = await FindClientAsync(ClientKey(userName), ct) ?? throw NoBooking(bookingId);
        var today = await _site.TodayAsync(ct);

        async Task<Appointment?> Find(CancellationToken c)
        {
            var (appts, truncated) = await Walk(async offset =>
            {
                var r = await _gw.Call((auth, cc) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestStartDate = SiteClock.ForMindbody(today.AddDays(-30).ToDateTime(TimeOnly.MinValue)),
                    RequestEndDate = SiteClock.ForMindbody(today.AddDays(LookupDays).ToDateTime(TimeOnly.MinValue)),
                    RequestLimit = PageSize,
                    RequestOffset = offset
                }, cancellationToken: cc), c);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            });
            var found = appts.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
            if (found == null && truncated) throw new StudioException(503, "The studio's bookings could not be read completely. Please try again.");
            return found;
        }

        var appt = await Find(ct);
        if (appt == null)
            return WasCancelled("appt", clientId, bookingId)
                ? new CancelResponse(bookingId.ToString(CultureInfo.InvariantCulture), "cancelled")
                : throw NoBooking(bookingId);
        if (!IsActive(appt)) return new CancelResponse(bookingId.ToString(CultureInfo.InvariantCulture), "cancelled");
        if (appt.StartDateTime != null && SiteClock.At(appt.StartDateTime.Value, zone) <= _site.UtcNow)
            throw StudioException.BadRequest("This session has already started and can no longer be cancelled.");

        await _gw.Converge($"cancel-appt:{clientId}:{bookingId}",
            async c => (await Find(c)) is not { } a || !IsActive(a) ? new object() : null,
            async c =>
            {
                await _gw.Call((auth, cc) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = auth,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = true }
                }, cancellationToken: cc), c);
                return new object();
            }, ct);
        RememberCancelled("appt", clientId, bookingId);
        return new CancelResponse(bookingId.ToString(CultureInfo.InvariantCulture), "cancelled");
    }

    private static StudioException NoBooking(long id) => StudioException.NotFound($"Booking {id} was not found.");

    // ------------------------------------------------------------------ 5. trainers

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken abort)
    {
        using var budget = MindbodyGateway.NewBudget(abort);
        var ct = budget.Token;
        var (staff, truncated) = await Walk(async offset =>
        {
            var r = await _gw.Call((auth, c) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var list = staff
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active,
                s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        if (list.Count > 0 && list.All(t => string.IsNullOrEmpty(t.Email) && string.IsNullOrEmpty(t.MobilePhone) && string.IsNullOrEmpty(t.HomePhone)))
            _logger.LogWarning("Every trainer came back without contact details: the studio login may lack the permission to view them");
        return new TrainerListResponse(list, truncated);
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<(List<T> Items, bool Truncated)> Walk<T>(Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> page)
    {
        var all = new List<T>();
        for (var p = 0; p < MaxPages; p++)
        {
            var offset = p * PageSize;
            var (items, total) = await page(offset);
            var n = items?.Count ?? 0;
            if (n > 0) all.AddRange(items!);
            if (n == 0 || (total.HasValue ? offset + n >= total : n < PageSize)) return (all, false);
        }
        return (all, true);
    }

    private static DateOnly? ParseDay(string? s, string name)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        // a full date-time: its own calendar date as written
        if (s.Length > 10 && s[4] == '-' && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d2)) return d2;
        throw StudioException.BadRequest($"'{name}' must be a date like 2026-12-31.");
    }

    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}(:?\d{2})?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static DateTimeOffset ParseInstant(string? s, string name)
    {
        if (string.IsNullOrWhiteSpace(s)) throw StudioException.BadRequest($"'{name}' is required.");
        if (!s.Contains('T') || !HasOffset.IsMatch(s.Trim()) ||
            !DateTimeOffset.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var v))
            throw StudioException.BadRequest($"'{name}' must be an ISO-8601 date-time with its UTC offset, like 2026-12-31T09:00:00-08:00.");
        return v;
    }
}

internal static class AvailabilityExtensions
{
    public static int? LocationId(this Availability a) => a.Location?.Id;
}
