using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio features on top of <see cref="MindbodyGateway"/>. The provider's records are the only state.</summary>
public sealed class StudioService
{
    public const int MAX_CLASS_RANGE_DAYS = 92;
    public const int MAX_SLOT_RANGE_DAYS = 366;
    public const int BOOKING_HORIZON_DAYS = 90;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(1);
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:\d{2})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly MindbodyGateway _mb;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, Converge converge, IMemoryCache cache, TimeProvider clock,
        ILogger<StudioService> logger)
    {
        _mb = mb;
        _converge = converge;
        _cache = cache;
        _clock = clock;
        _logger = logger;
    }

    // ================================================================= time & reference data ==========

    private async Task<TimeZoneInfo> SiteZone(CancellationToken ct)
    {
        var cached = await _cache.GetOrCreateAsync("studio:zone", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = ZoneTtl;
            var id = await _mb.GetSiteTimeZoneId(ct);
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(503, "The studio's time zone is not available.");
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
                    return TimeZoneInfo.FindSystemTimeZoneById(iana);
                _logger.LogError("Studio time zone id from Mindbody is not recognised");
                throw new StudioException(503, "The studio's time zone is not available.");
            }
        });
        return cached!;
    }

    /// <summary>
    /// Mindbody sends most date-times as site-local wall-clock time with no offset; the SDK parses those with the
    /// server machine's offset, so only the wall-clock part is meaningful. Re-anchor it in the site's zone.
    /// </summary>
    private static DateTimeOffset Wall(DateTimeOffset parsed, TimeZoneInfo tz)
    {
        var local = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(local)) local = local.AddHours(1);
        var offset = tz.IsAmbiguousTime(local) ? tz.GetAmbiguousTimeOffsets(local).Max() : tz.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    private static DateTimeOffset? Wall(DateTimeOffset? parsed, TimeZoneInfo tz) => parsed is { } p ? Wall(p, tz) : null;

    private static DateTimeOffset ToSite(DateTimeOffset t, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(t, tz);

    private static string Iso(DateTimeOffset t, TimeZoneInfo tz) =>
        ToSite(t, tz).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>Midnight (site local) at the start of a calendar day, with its real offset.</summary>
    private static DateTimeOffset DayStart(DateOnly day, TimeZoneInfo tz)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        if (tz.IsInvalidTime(local)) local = local.AddHours(1);
        var offset = tz.GetUtcOffset(tz.IsAmbiguousTime(local) ? local : local);
        return new DateTimeOffset(local, offset);
    }

    private static DateTimeOffset WallTime(DateOnly day, TimeOnly time, TimeZoneInfo tz, out bool exists)
    {
        var local = day.ToDateTime(time);
        exists = !tz.IsInvalidTime(local);
        var offset = exists
            ? (tz.IsAmbiguousTime(local) ? tz.GetAmbiguousTimeOffsets(local).Max() : tz.GetUtcOffset(local))
            : TimeSpan.Zero;
        return new DateTimeOffset(local, offset);
    }

    private DateOnly SiteToday(TimeZoneInfo tz) => DateOnly.FromDateTime(ToSite(_clock.GetUtcNow(), tz).DateTime);

    private Task<List<Location>> Locations(CancellationToken ct) => Cached("studio:locations", () => _mb.GetLocations(ct));
    private Task<List<SessionType>> SessionTypes(CancellationToken ct) => Cached("studio:sessiontypes", () => _mb.GetSessionTypes(ct));

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        var v = await _cache.GetOrCreateAsync(key, e =>
        {
            e.AbsoluteExpirationRelativeToNow = ReferenceTtl;
            return load();
        });
        return v!;
    }

    // ================================================================= F1 classes ======================

    public async Task<ListClassesResponse> ListClasses(string? from, string? to, Guid correlationId, CancellationToken ct)
    {
        var tz = await SiteZone(ct);
        var today = SiteToday(tz);
        var (fromDay, toDay) = ParseRange(from, to, today, defaultSpanDays: 7, fromFallback: today, MAX_CLASS_RANGE_DAYS);

        var start = DayStart(fromDay, tz);
        var endExclusive = DayStart(toDay.AddDays(1), tz);
        var (classes, truncated) = await _mb.GetClasses(start, DayStart(toDay, tz), schedulingWindow: true, null, ct);
        var locations = (await Locations(ct)).Where(l => l.Id.HasValue).ToDictionary(l => l.Id!.Value);

        var now = _clock.GetUtcNow();
        var response = new ListClassesResponse(correlationId) { Truncated = truncated };
        foreach (var c in classes.Where(c => c.Id.HasValue && c.StartDateTime.HasValue && c.EndDateTime.HasValue)
                     .OrderBy(c => Wall(c.StartDateTime!.Value, tz)))
        {
            var cStart = Wall(c.StartDateTime!.Value, tz);
            if (!IsOffered(c, cStart, locations, now, adminTimetable: false)) continue;
            if (cStart < start || cStart >= endExclusive) continue;
            response.Classes.Add(new StudioClassDto
            {
                ClassId = c.Id!.Value,
                Name = c.ClassDescription?.Name,
                StartTime = Iso(cStart, tz),
                EndTime = Iso(Wall(c.EndDateTime!.Value, tz), tz),
                LocationId = c.Location?.Id,
                LocationName = locations.TryGetValue(c.Location?.Id ?? -1, out var l) ? l.Name : c.Location?.Name,
                Trainer = c.Staff?.DisplayName ?? c.Staff?.Name ?? c.Staff?.FirstName,
                SpotsLeft = Math.Max(0, (c.MaxCapacity ?? 0) - (c.TotalBooked ?? 0))
            });
        }
        return response;
    }

    private static bool IsOffered(Class c, DateTimeOffset start, IReadOnlyDictionary<int, Location> locations, DateTimeOffset now, bool adminTimetable)
    {
        if (c.IsCanceled == true) return false;
        if (!adminTimetable && c.Active != true) return false;
        if (c.Location?.Id is not { } loc || !locations.ContainsKey(loc)) return false;
        if (start <= now) return false;
        if (c.MaxCapacity is not { } cap || c.TotalBooked is not { } booked || booked >= cap) return false;
        return true;
    }

    private static (DateOnly From, DateOnly To) ParseRange(string? from, string? to, DateOnly today, int defaultSpanDays,
        DateOnly fromFallback, int maxDays)
    {
        DateOnly f = fromFallback, t;
        if (!string.IsNullOrWhiteSpace(from) && !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out f))
            throw new StudioException(400, "'from' must be a date like 2026-12-31.");
        if (string.IsNullOrWhiteSpace(to)) t = f.AddDays(defaultSpanDays);
        else if (!DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
            throw new StudioException(400, "'to' must be a date like 2026-12-31.");
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber + 1 > maxDays)
            throw new StudioException(400, $"The range may cover at most {maxDays} days.");
        return (f, t);
    }

    // ================================================================= F2 session times ================

    public async Task<ListSlotsResponse> ListSlots(int? sessionTypeId, string? from, string? to, Guid correlationId,
        CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw new StudioException(400, "'from' and 'to' are required.");
        var tz = await SiteZone(ct);
        var (fromDay, toDay) = ParseRange(from, to, SiteToday(tz), 0, SiteToday(tz), MAX_SLOT_RANGE_DAYS);
        var type = await AppointmentType(sessionTypeId.Value, ct);

        var sets = await _mb.GetActiveSessionTimes(sessionTypeId.Value, ct);
        var times = sets.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var starts = times.Select(ParseTimeOfDay).Where(t => t.HasValue).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var now = _clock.GetUtcNow();
        var response = new ListSlotsResponse(correlationId) { SessionTypeId = sessionTypeId.Value };
        for (var day = fromDay; day <= toDay; day = day.AddDays(1))
        {
            foreach (var t in starts)
            {
                var start = WallTime(day, t, tz, out var exists);
                if (!exists || start <= now) continue;
                response.Slots.Add(new StudioSlotDto
                {
                    StartTime = Iso(start, tz),
                    EndTime = Iso(start.AddMinutes(minutes), tz)
                });
            }
        }
        return response;
    }

    private static TimeOnly? ParseTimeOfDay(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return TimeOnly.FromDateTime(dt);
        return null;
    }

    private async Task<SessionType> AppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var type = (await SessionTypes(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null || type.Type != Type1.Appointment)
            throw new StudioException(404, "That is not a one-to-one session type the studio offers.");
        return type;
    }

    // ================================================================= clients =========================

    /// <summary>The Mindbody client id for an eShop identity: stable, derived, never typed by a caller.</summary>
    public static string ClientIdFor(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "es" + Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }

    private async Task<ClientRef?> FindClientRef(string clientId, CancellationToken ct)
    {
        var c = await _mb.FindClient(clientId, ct);
        if (c is null) return null;
        if (c.Active == false)
            throw new StudioException(409, "Your studio account is inactive; please ask the front desk to reactivate it.");
        return new ClientRef(clientId);
    }

    private static readonly HashSet<string> SupportedRequiredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
        "ReferredBy", "HomeLocation"
    };

    /// <summary>The shopper's studio client, created once from their identity at their first booking.</summary>
    private async Task<ClientRef> ResolveClient(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var id = ClientIdFor(userName);
        return await _converge.Once<ClientRef>("client:" + id,
            c => FindClientRef(id, c),
            async c =>
            {
                if (details is null)
                    throw new StudioException(400,
                        "This is your first studio booking: include 'client' with your name, home location, address, city, state, postal code, date of birth, mobile number and how you heard of the studio.");
                await CreateClient(id, userName, details, c);
                return new ClientRef(id);
            }, ct);
    }

    private async Task CreateClient(string id, string userName, StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need("firstName", d.FirstName); Need("lastName", d.LastName); Need("addressLine1", d.AddressLine1);
        Need("city", d.City); Need("state", d.State); Need("postalCode", d.PostalCode);
        Need("mobilePhone", d.MobilePhone); Need("referredBy", d.ReferredBy);
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (d.BirthDate is null) missing.Add("birthDate");
        if (missing.Count > 0)
            throw new StudioException(400, "Missing client details: " + string.Join(", ", missing) + ".");
        if (d.BirthDate!.Value >= DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "birthDate must be in the past.");

        if (!(await Locations(ct)).Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(404, "That home location is not one of the studio's locations.");
        var referrals = await Cached("studio:referrals", () => _mb.GetReferralTypes(ct));
        if (!referrals.Contains(d.ReferredBy!))
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".");
        var required = await Cached("studio:requiredfields", () => _mb.GetRequiredClientFields(ct));
        var email = EmailOrNull(userName);
        var unsatisfiable = required.Where(f => !SupportedRequiredFields.Contains(f)
                                                && !(email is not null && f.Equals("Email", StringComparison.OrdinalIgnoreCase))).ToList();
        if (unsatisfiable.Count > 0)
            throw new StudioException(422, "The studio requires details this app cannot collect (" +
                                           string.Join(", ", unsatisfiable) + "); please sign up at the front desk.");

        await _mb.AddClient(new AddClientRequest
        {
            NewId = id,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(d.BirthDate.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = d.ReferredBy,
            HomeLocation = new Location { Id = d.HomeLocationId }
        }, ct);
        _logger.LogInformation("Studio client created for a shopper");
    }

    private static string? EmailOrNull(string userName) =>
        MailAddress.TryCreate(userName, out var m) && m.Address == userName ? userName : null;

    private async Task<ClientRef> ExistingClient(string userName, CancellationToken ct) =>
        await FindClientRef(ClientIdFor(userName), ct)
        ?? throw new StudioException(404, "No studio account exists for this shopper yet.");

    // ================================================================= F3a/F6 class booking ============

    public async Task<BookingResponse> BookClass(string userName, int classId, StudioClientDetails? details,
        Guid correlationId, CancellationToken ct)
    {
        var client = await ResolveClient(userName, details, ct);
        return await BookClassFor(client, classId, adminTimetable: false, correlationId, ct);
    }

    public async Task<BookingResponse> AdminBookClass(string? shopper, int classId, Guid correlationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.");
        var client = await ExistingClient(shopper, ct);
        return await BookClassFor(client, classId, adminTimetable: true, correlationId, ct);
    }

    private async Task<BookingResponse> BookClassFor(ClientRef client, int classId, bool adminTimetable,
        Guid correlationId, CancellationToken ct)
    {
        var tz = await SiteZone(ct);
        // The class must be one the studio offers, read from the timetable (never trusted from the caller).
        var today = SiteToday(tz);
        var (found, _) = await _mb.GetClasses(DayStart(today, tz), DayStart(today.AddDays(BOOKING_HORIZON_DAYS), tz),
            schedulingWindow: !adminTimetable, new[] { classId }, ct);
        var cls = found.FirstOrDefault(x => x.Id == classId);
        var locations = (await Locations(ct)).Where(l => l.Id.HasValue).ToDictionary(l => l.Id!.Value);
        if (cls is null || cls.IsCanceled == true || cls.Location?.Id is not { } loc || !locations.ContainsKey(loc)
            || (!adminTimetable && cls.Active != true) || cls.StartDateTime is null)
            throw new StudioException(404, "That class is not in the studio's timetable.");
        var st = Wall(cls.StartDateTime.Value, tz);
        var en = Wall(cls.EndDateTime, tz) ?? st;
        var classDay = DayStart(DateOnly.FromDateTime(st.DateTime), tz);

        var result = await _converge.Once<BookingResult>($"class:{client.Id}:{classId}",
            async c =>
            {
                var visits = await _mb.GetClientVisits(client.Id, classDay, classDay, c);
                var visit = visits.FirstOrDefault(v => v.ClassId == classId && IsLiveVisit(v));
                return visit is null ? null : new BookingResult(BookingIdForClass(classId, visit.Id), classId, null, loc, null, st, en);
            },
            async c =>
            {
                if (st <= _clock.GetUtcNow())
                    throw new StudioException(409, "That class has already started.");
                if (cls.MaxCapacity is not { } cap || cls.TotalBooked is not { } booked || booked >= cap)
                    throw new StudioException(409, "That class is full.");

                var visit = await _mb.AddClientToClass(client.Id, classId, c);
                if (visit is null || visit.WaitlistEntryId is not null)
                    throw new StudioException(409, "That class is full.");
                return new BookingResult(BookingIdForClass(classId, visit.Id), classId, null, loc, null, st, en);
            }, ct);

        return new BookingResponse(correlationId)
        {
            BookingId = result.BookingId, ClassId = result.ClassId, LocationId = result.LocationId,
            StartTime = Iso(result.Start, tz), EndTime = Iso(result.End, tz)
        };
    }

    /// <summary>A visit that still holds a place (not removed, not late-cancelled).</summary>
    private static bool IsLiveVisit(Visit v) =>
        v.LateCancelled != true
        && !(v.AdditionalProperties.TryGetValue<string>("Action", out var action) && action == "Removed");

    private static string BookingIdForClass(int classId, long? visitId) => $"{classId}-{visitId}";

    // ================================================================= F3b appointment booking =========

    public async Task<BookingResponse> BookAppointment(string userName, BookAppointmentRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.StartTime) || !HasOffset.IsMatch(req.StartTime.Trim())
            || !DateTimeOffset.TryParse(req.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with its UTC offset, e.g. 2026-12-31T09:00:00-05:00.");

        var tz = await SiteZone(ct);
        var type = await AppointmentType(req.SessionTypeId, ct);
        if (!(await Locations(ct)).Any(l => l.Id == req.LocationId))
            throw new StudioException(404, "That location is not one of the studio's locations.");
        var now = _clock.GetUtcNow();
        if (start <= now) throw new StudioException(409, "That time has already passed.");
        if (start > now.AddDays(BOOKING_HORIZON_DAYS)) throw new StudioException(409, "That time is too far ahead to book.");

        var client = await ResolveClient(userName, req.Client, ct);
        var key = $"eshop:{client.Id}:{req.SessionTypeId}:{start.ToUnixTimeSeconds()}";
        var day = DateOnly.FromDateTime(ToSite(start, tz).DateTime);
        var dayStart = DayStart(day, tz);

        var result = await _converge.Once<BookingResult>(key,
            async c =>
            {
                var appts = await _mb.GetStaffAppointments(client.Id, null, dayStart, dayStart, c);
                var mine = appts.FirstOrDefault(a => IsActive(a)
                                                     && (a.PartnerExternalId == key
                                                         || (a.SessionTypeId == req.SessionTypeId && Wall(a.StartDateTime, tz) == start)));
                return mine is null ? null : FromAppointment(mine, tz, req);
            },
            async c =>
            {
                var availabilities = await _mb.GetBookableItems(req.SessionTypeId, req.LocationId, req.StaffId, dayStart,
                    dayStart, c);
                var match = availabilities
                    .Where(a => a.ShowPublic != false && a.Staff?.Id is not null && a.Location?.Id == req.LocationId
                                && a.SessionType?.Id == req.SessionTypeId && Wall(a.StartDateTime, tz) <= start
                                && start <= Wall(a.BookableEndDateTime ?? a.EndDateTime, tz))
                    .OrderBy(a => a.Staff!.Id).FirstOrDefault();
                if (match is null)
                    throw new StudioException(409, "That time is not available for booking.");
                if (!await OnStartGrid(req.SessionTypeId, start, tz, c))
                    throw new StudioException(409, "Sessions of this type cannot start at that time.");
                if (type.ResourceRequired == true)
                    throw new StudioException(422, "This session type needs a room or resource the app cannot choose; please book at the front desk.");

                var added = await _mb.AddAppointment(new AddAppointmentRequest
                {
                    ClientId = client.Id,
                    LocationId = req.LocationId,
                    SessionTypeId = req.SessionTypeId,
                    StaffId = match.Staff!.Id,
                    StartDateTime = MindbodyGateway.Wire(ToSite(start, tz)),
                    PartnerExternalId = key,
                    ApplyPayment = false
                }, c);
                if (added?.Id is null) throw new StudioException(502, "The studio system did not confirm the booking.");
                // Built from what was asked for: the echo of the new appointment's times is not reliable.
                var minutes = added.Duration ?? type.DefaultTimeLength ?? 60;
                return new BookingResult($"{ToSite(start, tz):yyyyMMdd}-{added.Id}", null, req.SessionTypeId, req.LocationId,
                    match.Staff!.Id, start, start.AddMinutes(minutes));
            }, ct);

        return new BookingResponse(Guid.NewGuid())
        {
            BookingId = result.BookingId, SessionTypeId = result.SessionTypeId, LocationId = result.LocationId,
            StaffId = result.StaffId, StartTime = Iso(result.Start, tz), EndTime = Iso(result.End, tz)
        };
    }

    private async Task<bool> OnStartGrid(int sessionTypeId, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var sets = await _mb.GetActiveSessionTimes(sessionTypeId, ct);
        var grid = (sets.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [])
            .Select(ParseTimeOfDay).Where(t => t.HasValue).Select(t => t!.Value).ToList();
        if (grid.Count == 0) return true; // nothing readable to check against
        var local = TimeOnly.FromDateTime(ToSite(start, tz).DateTime);
        return grid.Contains(local);
    }

    private static bool IsActive(Appointment a) =>
        a.Status != MindbodyPublicApi.Models.Enums.Status.Cancelled && a.Status != MindbodyPublicApi.Models.Enums.Status.LateCancelled;

    private static BookingResult FromAppointment(Appointment a, TimeZoneInfo tz, BookAppointmentRequest req)
    {
        var start = Wall(a.StartDateTime, tz) ?? default;
        return new BookingResult($"{start:yyyyMMdd}-{a.Id}", null, a.SessionTypeId ?? req.SessionTypeId,
            a.LocationId ?? req.LocationId, a.StaffId, start, Wall(a.EndDateTime, tz) ?? start);
    }

    // ================================================================= F4 cancel =======================

    public async Task<CancelBookingResponse> CancelClassBooking(string userName, string bookingId, Guid correlationId,
        CancellationToken ct)
    {
        var parts = bookingId.Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var classId) || !long.TryParse(parts[1], out var visitId))
            throw new StudioException(400, "That booking id is not valid.");
        var client = await FindClientRef(ClientIdFor(userName), ct);
        if (client is null) throw new StudioException(404, "That booking was not found among your bookings.");

        // Only the caller's own visits are ever looked at, so only the caller's own booking can be cancelled here.
        // A booking id that is not among them is either already cancelled (a repeat) or not theirs: nothing to do.
        var tz = await SiteZone(ct);
        var from = DayStart(SiteToday(tz), tz);
        var to = DayStart(SiteToday(tz).AddDays(BOOKING_HORIZON_DAYS), tz);
        var mine = await _mb.GetClientVisits(client.Id, from, to, ct);
        var visit = mine.FirstOrDefault(v => v.Id == visitId && v.ClassId == classId && IsLiveVisit(v));
        if (visit is null) return new CancelBookingResponse(correlationId) { BookingId = bookingId };
        if (Wall(visit.StartDateTime, tz) is { } st && st <= _clock.GetUtcNow())
            throw new StudioException(409, "That class has already started and can no longer be cancelled here.");
        if (visitId > int.MaxValue) throw new StudioException(400, "That booking id is not valid.");

        await _converge.Once<CancelResult>($"cancel-class:{client.Id}:{visitId}",
            async c =>
            {
                var again = await _mb.GetClientVisits(client.Id, from, to, c);
                return again.Any(v => v.Id == visitId && IsLiveVisit(v)) ? null : new CancelResult(bookingId);
            },
            async c =>
            {
                await _mb.RemoveClientFromClass(client.Id, classId, (int)visitId, c);
                return new CancelResult(bookingId);
            }, ct);
        return new CancelBookingResponse(correlationId) { BookingId = bookingId };
    }

    public async Task<CancelBookingResponse> CancelAppointmentBooking(string userName, string bookingId, Guid correlationId,
        CancellationToken ct)
    {
        var parts = bookingId.Split('-');
        if (parts.Length != 2 || !DateOnly.TryParseExact(parts[0], "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day) || !long.TryParse(parts[1], out var appointmentId))
            throw new StudioException(400, "That booking id is not valid.");
        var client = await FindClientRef(ClientIdFor(userName), ct);
        if (client is null) throw new StudioException(404, "That booking was not found among your bookings.");

        var tz = await SiteZone(ct);
        var dayStart = DayStart(day, tz);
        var appts = await _mb.GetStaffAppointments(null, new[] { appointmentId }, dayStart, dayStart, ct);
        var appt = appts.FirstOrDefault(a => a.Id == appointmentId);
        if (appt is null || !IsActive(appt)) return new CancelBookingResponse(correlationId) { BookingId = bookingId };
        if (appt.ClientId != client.Id) throw new StudioException(404, "That booking was not found among your bookings.");
        if (Wall(appt.StartDateTime, tz) is { } st && st <= _clock.GetUtcNow())
            throw new StudioException(409, "That session has already started and can no longer be cancelled here.");

        await _converge.Once<CancelResult>($"cancel-appt:{client.Id}:{appointmentId}",
            async c =>
            {
                var again = (await _mb.GetStaffAppointments(null, new[] { appointmentId }, dayStart, dayStart, c))
                    .FirstOrDefault(a => a.Id == appointmentId);
                return again is null || !IsActive(again) ? new CancelResult(bookingId) : null;
            },
            async c =>
            {
                await _mb.CancelAppointment(appointmentId, c);
                return new CancelResult(bookingId);
            }, ct);
        return new CancelBookingResponse(correlationId) { BookingId = bookingId };
    }

    // ================================================================= F5 trainers =====================

    public async Task<ListTrainersResponse> ListTrainers(Guid correlationId, CancellationToken ct)
    {
        var (staff, truncated) = await _mb.GetStaff(ct);
        if (staff.Count > 0 && staff.All(s => string.IsNullOrEmpty(s.Email) && string.IsNullOrEmpty(s.MobilePhone)
                                              && string.IsNullOrEmpty(s.HomePhone) && string.IsNullOrEmpty(s.WorkPhone)
                                              && string.IsNullOrEmpty(s.Address)))
            throw new StudioException(502, "The studio login this app uses is not permitted to view staff contact details.");

        return new ListTrainersResponse(correlationId)
        {
            Truncated = truncated,
            Trainers = staff.Select(s => new StudioTrainerDto
            {
                Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName,
                Email = s.Email, MobilePhone = s.MobilePhone, HomePhone = s.HomePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Active = s.Active, ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor,
                ImageUrl = s.ImageUrl
            }).ToList()
        };
    }
}
