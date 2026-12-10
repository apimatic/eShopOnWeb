using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio features. Every public method runs inside one call budget (<see cref="Budget"/>), applies the
/// rules the studio itself would otherwise refuse with, and settles repeats against Mindbody's own records.
/// </summary>
public sealed class StudioService
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan FactsTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);

    /// <summary>How far ahead the timetable is searched when a class or booking is looked up by id.</summary>
    private const int LookupDaysBack = 7;
    private const int LookupDaysAhead = 400;
    private const int MaxRangeDays = 1100;

    private readonly StudioGateway _gateway;
    private readonly Converge _converge;
    private readonly BookingIds _ids;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    private readonly AsyncTtl<TimeZoneInfo> _zone;
    private readonly AsyncTtl<List<Location>> _locations;
    private readonly AsyncTtl<List<SessionType>> _sessionTypes;
    private readonly AsyncTtl<IReadOnlyList<string>> _referrals;

    public StudioService(StudioGateway gateway, Converge converge, BookingIds ids, TimeProvider time, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _converge = converge;
        _ids = ids;
        _time = time;
        _logger = logger;
        _zone = new AsyncTtl<TimeZoneInfo>(time, ZoneTtl, async ct => ResolveZone(await _gateway.GetSiteTimeZoneName(ct)));
        _locations = new AsyncTtl<List<Location>>(time, FactsTtl, _gateway.GetLocations);
        _sessionTypes = new AsyncTtl<List<SessionType>>(time, FactsTtl, _gateway.GetSessionTypes);
        _referrals = new AsyncTtl<IReadOnlyList<string>>(time, FactsTtl, _gateway.GetReferralTypes);
    }

    // ---- budget & time ----------------------------------------------------------------------------------------

    /// <summary>One deadline for all the Mindbody calls of one request. Reads also stop when the caller hangs up;
    /// a write runs on the budget alone so a hang-up never cuts it after Mindbody may have acted.</summary>
    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _budget = new(CallBudget);
        private readonly CancellationTokenSource _read;

        public Budget(CancellationToken requestAborted)
        {
            _read = CancellationTokenSource.CreateLinkedTokenSource(_budget.Token, requestAborted);
        }

        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _budget.Token;

        public void Dispose()
        {
            _read.Dispose();
            _budget.Dispose();
        }
    }

    private static TimeZoneInfo ResolveZone(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windows))
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(windows);
                }
                if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana))
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(iana);
                }
            }
        }

        throw StudioException.Upstream("studio_time_zone_unresolved", "The studio's time zone could not be determined.");
    }

    /// <summary>
    /// Mindbody sends many date-times as site-local wall-clock readings without an offset. The SDK's JSON reader
    /// gives those the offset of the machine the app runs on, so only the clock reading (<c>DateTime</c>) is
    /// trustworthy: it is kept and given the site's real offset.
    /// </summary>
    private static DateTimeOffset FromSiteClock(DateTimeOffset sdkValue, TimeZoneInfo zone) => FromSiteClock(sdkValue.DateTime, zone);

    private static DateTimeOffset FromSiteClock(DateTime clock, TimeZoneInfo zone)
    {
        clock = DateTime.SpecifyKind(clock, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (zone.IsAmbiguousTime(clock))
        {
            offset = zone.GetAmbiguousTimeOffsets(clock).Max(); // first occurrence (daylight time)
        }
        else
        {
            offset = zone.GetUtcOffset(clock);
        }

        return new DateTimeOffset(clock, offset);
    }

    /// <summary>A calendar date as the UTC instant Mindbody reads the date part of.</summary>
    private static DateTimeOffset DateParam(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>The last moment of a calendar day: an end of 00:00 would leave out that day's own items.</summary>
    private static DateTimeOffset EndOfDay(DateOnly d) => new(d.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);

    private async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await _zone.GetAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    private static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return d;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return DateOnly.FromDateTime(dto.DateTime);
        }

        throw StudioException.BadRequest("invalid_date", $"'{name}' must be a date such as 2026-12-31.");
    }

    // ---- F1 classes -------------------------------------------------------------------------------------------

    public async Task<StudioClassListResponse> ListClasses(string? fromText, string? toText, CancellationToken abort)
    {
        var from = ParseDate(fromText, "from");
        var to = ParseDate(toText, "to");
        using var budget = new Budget(abort);
        var today = await TodayAsync(budget.Read);
        from ??= today;
        to ??= fromText == null ? today.AddDays(7) : from.Value;
        ValidateRange(from.Value, to.Value);

        var zone = await _zone.GetAsync(budget.Read);
        var raw = await _gateway.GetClasses(DateParam(from.Value), EndOfDay(to.Value), null, null, true, budget.Read);
        var now = _time.GetUtcNow();

        var classes = new List<StudioClassDto>();
        foreach (var c in raw)
        {
            if (c.Id is not int id || c.StartDateTime is not { } start || c.EndDateTime is not { } end)
            {
                continue;
            }

            var startTime = FromSiteClock(start, zone);
            var endTime = FromSiteClock(end, zone);
            var refusal = ClassRefusal(c, endTime, now);
            if (refusal != null)
            {
                continue;
            }

            classes.Add(ToDto(c, id, startTime, endTime));
        }

        // Defensive: Mindbody compares dates, so only keep what really starts inside the requested days.
        classes = classes
            .Where(c => DateOnly.FromDateTime(c.StartTime.DateTime) >= from.Value && DateOnly.FromDateTime(c.StartTime.DateTime) <= to.Value)
            .OrderBy(c => c.StartTime).ThenBy(c => c.Id)
            .ToList();
        return new StudioClassListResponse(from.Value, to.Value, classes);
    }

    private static StudioClassDto ToDto(Class c, int id, DateTimeOffset start, DateTimeOffset end)
    {
        int? spots = c.MaxCapacity is int max && c.TotalBooked is int booked ? Math.Max(0, max - booked) : null;
        var trainer = c.Staff == null
            ? null
            : (c.Staff.DisplayName ?? c.Staff.Name ?? $"{c.Staff.FirstName} {c.Staff.LastName}".Trim());
        return new StudioClassDto(id, c.ClassDescription?.Name, c.ClassDescription?.Description, start, end,
            c.Location?.Id, c.Location?.Name, trainer, spots);
    }

    /// <summary>Why a shopper cannot attend the class, or null when they can.</summary>
    private static (string Code, string Message)? ClassRefusal(Class c, DateTimeOffset end, DateTimeOffset now)
    {
        if (c.IsCanceled == true)
        {
            return ("class_cancelled", "The class has been cancelled.");
        }
        if (c.Active == false)
        {
            return ("class_not_active", "The class is not open for booking.");
        }
        if (c.IsAvailable == false)
        {
            return ("class_not_bookable", "The class cannot be booked online right now.");
        }
        if (c.WebCapacity == 0)
        {
            return ("class_not_bookable", "The class cannot be booked online.");
        }
        if (end <= now)
        {
            return ("class_in_the_past", "The class has already finished.");
        }
        if ((c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max)
            || (c.WebCapacity is int web && c.WebBooked is int webBooked && webBooked >= web))
        {
            return ("class_full", "The class is full.");
        }

        return null;
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from)
        {
            throw StudioException.BadRequest("invalid_range", "'to' must not be before 'from'.");
        }
        if (to.DayNumber - from.DayNumber > MaxRangeDays)
        {
            throw StudioException.BadRequest("range_too_large", $"The range may span at most {MaxRangeDays} days.");
        }
    }

    // ---- F2 session times -------------------------------------------------------------------------------------

    public async Task<StudioSlotListResponse> ListSlots(int? sessionTypeId, string? fromText, string? toText, CancellationToken abort)
    {
        if (sessionTypeId is not int typeId)
        {
            throw StudioException.BadRequest("session_type_required", "'sessionTypeId' is required.");
        }

        var from = ParseDate(fromText, "from");
        var to = ParseDate(toText, "to");
        if (from == null || to == null)
        {
            throw StudioException.BadRequest("range_required", "'from' and 'to' dates are required.");
        }
        ValidateRange(from.Value, to.Value);

        using var budget = new Budget(abort);
        var type = await RequireAppointmentType(typeId, budget.Read);
        var zone = await _zone.GetAsync(budget.Read);
        var grid = await _gateway.GetActiveSessionTimes(typeId, budget.Read);

        var times = grid.SessionTypeActiveSessionTimes?
            .FirstOrDefault(s => s.SessionTypeId == typeId)?.ActiveSessionTimes ?? new List<string>();
        var starts = times
            .Select(t => TimeOnly.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var v) ? (TimeOnly?)v : null)
            .Where(t => t != null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var t in starts)
            {
                var clock = day.ToDateTime(t);
                if (zone.IsInvalidTime(clock))
                {
                    continue; // skipped by a spring-forward change
                }

                var start = FromSiteClock(clock, zone);
                slots.Add(new StudioSlotDto(start, FromSiteClock(clock + length, zone)));
            }
        }

        return new StudioSlotListResponse(typeId, type.Name, from.Value, to.Value, slots);
    }

    private async Task<SessionType> RequireAppointmentType(int id, CancellationToken ct)
    {
        var types = await _sessionTypes.GetAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == id && t.Type == Type1.Appointment);
        return type ?? throw StudioException.NotFound("session_type_not_found",
            "That session type is not offered by the studio for one-to-one sessions.");
    }

    // ---- studio clients ---------------------------------------------------------------------------------------

    private sealed record StudioClient(string Id);

    /// <summary>The studio client id of an eShop identity: stable, derived from the user name, letters and digits only.</summary>
    internal static string ClientIdFor(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "eshop" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    private async Task<StudioClient?> FindClient(string clientId, CancellationToken ct)
    {
        var found = await _gateway.FindClient(clientId, ct);
        return found?.Id == null ? null : new StudioClient(found.Id);
    }

    /// <summary>The studio client for the user; created once, from <paramref name="details"/>, when it does not exist.</summary>
    private async Task<StudioClient> EnsureClient(string userName, string? accountEmail, StudioClientDetails? details,
        Budget budget)
    {
        var clientId = ClientIdFor(userName);
        if (await FindClient(clientId, budget.Read) is { } existing)
        {
            return existing;
        }

        var email = accountEmail ?? (userName.Contains('@') ? userName : null);
        var body = await BuildNewClient(clientId, email, details, budget.Read);
        _logger.LogInformation("Creating studio client {ClientId}", clientId);
        return await _converge.Once<StudioClient>($"client:{clientId}",
            ct => FindClient(clientId, ct),
            async ct =>
            {
                var r = await _gateway.AddClient(body, ct);
                var id = r.Client?.Id ?? clientId;
                return new StudioClient(id);
            },
            budget.Write);
    }

    private async Task<AddClientRequest> BuildNewClient(string clientId, string? email, StudioClientDetails? d, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var required = await _gateway.GetRequiredClientFields(ct);
        var missing = new List<string>();
        void Need(bool present, string name)
        {
            if (!present)
            {
                missing.Add(name);
            }
        }

        Need(!string.IsNullOrWhiteSpace(d.FirstName), "firstName");
        Need(!string.IsNullOrWhiteSpace(d.LastName), "lastName");
        Need(d.HomeLocationId != null, "homeLocationId");
        Need(!string.IsNullOrWhiteSpace(d.StreetAddress), "streetAddress");
        Need(!string.IsNullOrWhiteSpace(d.City), "city");
        Need(!string.IsNullOrWhiteSpace(d.State), "state");
        Need(!string.IsNullOrWhiteSpace(d.PostalCode), "postalCode");
        Need(!string.IsNullOrWhiteSpace(d.DateOfBirth), "dateOfBirth");
        Need(!string.IsNullOrWhiteSpace(d.MobilePhone), "mobilePhone");
        Need(!string.IsNullOrWhiteSpace(d.ReferredBy), "referredBy");
        var emailValue = !string.IsNullOrWhiteSpace(email) ? email : d.Email;
        if (required.Any(f => string.Equals(f, "Email", StringComparison.OrdinalIgnoreCase)))
        {
            Need(!string.IsNullOrWhiteSpace(emailValue), "email");
        }

        if (missing.Count > 0)
        {
            throw StudioException.BadRequest("client_details_required",
                "A first booking needs these details of the new studio client: " + string.Join(", ", missing) + ".");
        }

        var known = new[] { "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode",
            "MobilePhone", "ReferredBy", "HomeLocation" };
        var unmapped = required.Where(f => !known.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unmapped.Count > 0)
        {
            throw StudioException.Unprocessable("studio_requires_more",
                "The studio also requires: " + string.Join(", ", unmapped) + ". Please contact the studio.");
        }

        if (!DateOnly.TryParseExact(d.DateOfBirth!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
        {
            throw StudioException.BadRequest("invalid_date_of_birth", "'dateOfBirth' must be a past date such as 1990-05-17.");
        }

        var locations = await _locations.GetAsync(ct);
        var home = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (home?.Id == null)
        {
            throw StudioException.BadRequest("unknown_location", "'homeLocationId' is not one of the studio's locations.");
        }

        var referrals = await _referrals.GetAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
        {
            throw StudioException.BadRequest("unknown_referral",
                "'referredBy' must be one of: " + string.Join(", ", referrals) + ".");
        }

        return new AddClientRequest
        {
            NewId = clientId,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = emailValue,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = DateParam(dob),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = home.Id },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
    }

    // ---- classes: book / cancel -------------------------------------------------------------------------------

    private async Task<(Class Class, DateTimeOffset Start, DateTimeOffset End)> LookUpClass(int classId, bool shopper, CancellationToken ct)
    {
        var zone = await _zone.GetAsync(ct);
        var today = await TodayAsync(ct);
        var found = (await _gateway.GetClasses(DateParam(today.AddDays(-LookupDaysBack)), EndOfDay(today.AddDays(LookupDaysAhead)),
            null, new[] { classId }, shopper, ct)).FirstOrDefault(c => c.Id == classId);
        if (found?.StartDateTime is not { } start || found.EndDateTime is not { } end)
        {
            throw StudioException.NotFound("class_not_found", "There is no such class in the timetable.");
        }

        return (found, FromSiteClock(start, zone), FromSiteClock(end, zone));
    }

    private static bool IsActiveVisit(Visit v) => v.Action != Action1.Removed && v.LateCancelled != true;

    public async Task<ClassBookingResponse> BookClass(string userName, ClassBookingRequest request, CancellationToken abort)
    {
        if (request.ClassId is not int classId)
        {
            throw StudioException.BadRequest("class_required", "'classId' is required.");
        }

        using var budget = new Budget(abort);
        var (cls, start, end) = await LookUpClass(classId, shopper: true, budget.Read);
        var refusal = ClassRefusal(cls, end, _time.GetUtcNow());
        if (refusal is { } r)
        {
            throw StudioException.Conflict(r.Code, r.Message);
        }

        var client = await EnsureClient(userName, null, request, budget);
        return await BookClassFor(client, cls, start, end, budget);
    }

    public async Task<ClassBookingResponse> AdminBookClass(string shopperUserName, string? shopperEmail,
        AdminClassBookingRequest request, CancellationToken abort)
    {
        if (request.ClassId is not int classId)
        {
            throw StudioException.BadRequest("class_required", "'classId' is required.");
        }

        using var budget = new Budget(abort);
        var (cls, start, end) = await LookUpClass(classId, shopper: false, budget.Read);
        var client = await EnsureClient(shopperUserName, shopperEmail, request, budget);
        return await BookClassFor(client, cls, start, end, budget);
    }

    private async Task<ClassBookingResponse> BookClassFor(StudioClient client, Class cls, DateTimeOffset start, DateTimeOffset end, Budget budget)
    {
        var classId = cls.Id!.Value;
        var classDay = DateOnly.FromDateTime(start.DateTime);
        var visit = await _converge.Once<Visit>($"class:{client.Id}:{classId}",
            async ct => (await _gateway.GetClientVisits(client.Id, DateParam(classDay.AddDays(-1)), EndOfDay(classDay.AddDays(1)), ct))
                .FirstOrDefault(v => v.ClassId == classId && IsActiveVisit(v)),
            async ct =>
            {
                var added = await _gateway.AddClientToClass(client.Id, classId, ct);
                if (added?.Id == null)
                {
                    throw StudioException.Upstream("studio_unavailable", "The studio did not confirm the booking.");
                }
                if (added.WaitlistEntryId != null)
                {
                    throw StudioException.Conflict("class_full", "The class is full.");
                }

                return new Visit { Id = added.Id, ClientId = client.Id, ClassId = classId };
            }, budget.Write);

        return new ClassBookingResponse(_ids.ForClass(client.Id, visit.Id ?? 0, classId), classId, cls.ClassDescription?.Name, start, end);
    }

    public async Task CancelClassBooking(string userName, string bookingId, CancellationToken abort)
    {
        var clientId = ClientIdFor(userName);
        if (!_ids.TryParseClass(clientId, bookingId, out var visitId, out var classId))
        {
            throw StudioException.NotFound("booking_not_found", "There is no such booking.");
        }

        using var budget = new Budget(abort);
        var today = await TodayAsync(budget.Read);
        Task<List<Visit>> Visits(CancellationToken ct) => _gateway.GetClientVisits(clientId,
            DateParam(today.AddDays(-LookupDaysBack)), EndOfDay(today.AddDays(LookupDaysAhead)), ct);

        var active = (await Visits(budget.Read)).FirstOrDefault(v => v.Id == visitId && v.ClassId == classId && IsActiveVisit(v));
        if (active == null)
        {
            return; // Mindbody no longer lists it: it was cancelled before, and that is the success
        }

        await _converge.Once<Visit>($"cancel-class:{clientId}:{visitId}",
            async ct => (await Visits(ct)).Any(v => v.Id == visitId && IsActiveVisit(v)) ? null : new Visit { Id = visitId, Action = Action1.Removed },
            async ct =>
            {
                await _gateway.RemoveClientFromClass(clientId, classId, checked((int)visitId), ct);
                return new Visit { Id = visitId, Action = Action1.Removed };
            }, budget.Write);
    }

    // ---- appointments: book / cancel --------------------------------------------------------------------------

    public async Task<AppointmentBookingResponse> BookAppointment(string userName, AppointmentBookingRequest request, CancellationToken abort)
    {
        if (request.SessionTypeId is not int typeId)
        {
            throw StudioException.BadRequest("session_type_required", "'sessionTypeId' is required.");
        }
        if (request.LocationId is not int locationId)
        {
            throw StudioException.BadRequest("location_required", "'locationId' is required.");
        }
        if (string.IsNullOrWhiteSpace(request.StartTime)
            || !DateTimeOffset.TryParse(request.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var requested))
        {
            throw StudioException.BadRequest("start_time_required", "'startTime' must be an ISO-8601 date-time with its UTC offset.");
        }

        using var budget = new Budget(abort);
        var type = await RequireAppointmentType(typeId, budget.Read);
        var locations = await _locations.GetAsync(budget.Read);
        if (locations.All(l => l.Id != locationId))
        {
            throw StudioException.BadRequest("unknown_location", "'locationId' is not one of the studio's locations.");
        }

        var zone = await _zone.GetAsync(budget.Read);
        var localStart = TimeZoneInfo.ConvertTime(requested, zone);
        var clock = DateTime.SpecifyKind(localStart.DateTime, DateTimeKind.Unspecified);
        if (localStart <= _time.GetUtcNow())
        {
            throw StudioException.Conflict("slot_in_the_past", "That time has already passed.");
        }

        // The start must be one of the times the studio offers for the session type ...
        var grid = await _gateway.GetActiveSessionTimes(typeId, budget.Read);
        var offered = grid.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == typeId)?.ActiveSessionTimes ?? new List<string>();
        var onGrid = offered.Any(t => TimeOnly.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var v)
                                      && v == TimeOnly.FromDateTime(clock));
        if (!onGrid)
        {
            throw StudioException.Conflict("slot_not_offered", "The studio does not start that session type at that time.");
        }

        // ... and a trainer has to be free then.
        var bookDay = DateOnly.FromDateTime(clock);
        var items = await _gateway.GetBookableItems(typeId, DateParam(bookDay), EndOfDay(bookDay), new[] { locationId }, type.ResourceRequired == true, budget.Read);
        Availability? slot = null;
        foreach (var a in items)
        {
            if (a.Location?.Id != locationId || a.StartDateTime is not { } s || (request.StaffId != null && a.Staff?.Id != request.StaffId))
            {
                continue;
            }

            var from = s.DateTime;
            var lastStart = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime;
            if (lastStart == null)
            {
                continue;
            }
            if (a.BookableEndDateTime == null)
            {
                lastStart = lastStart.Value.AddMinutes(-(type.DefaultTimeLength ?? 60));
            }

            if (clock >= from && clock <= lastStart.Value)
            {
                slot = a;
                break;
            }
        }

        if (slot == null)
        {
            throw StudioException.Conflict("slot_not_available", "No trainer is free for that session at that time.");
        }

        var client = await EnsureClient(userName, null, request, budget);
        var key = $"eshop:{client.Id}:{typeId}:{localStart.UtcDateTime:yyyyMMddTHHmm}";
        var lookupDay = DateOnly.FromDateTime(clock);

        var appointment = await _converge.Once<Appointment>($"appointment:{key}",
            async ct => (await _gateway.GetStaffAppointments(client.Id, DateParam(lookupDay.AddDays(-1)), EndOfDay(lookupDay.AddDays(1)), null, ct))
                .FirstOrDefault(a => a.ClientId == client.Id && a.SessionTypeId == typeId && a.StartDateTime?.DateTime == clock
                                     && !IsCancelled(a)),
            async ct => await _gateway.AddAppointment(new AddAppointmentRequest
            {
                ClientId = client.Id,
                LocationId = locationId,
                SessionTypeId = typeId,
                StaffId = slot.Staff?.Id,
                StartDateTime = new DateTimeOffset(clock, TimeSpan.Zero), // Mindbody reads the clock as site-local
                PartnerExternalId = key,
                SendEmail = false,
                ResourceIds = type.ResourceRequired == true ? ResourceIdsOf(slot) : null,
            }, ct) ?? throw StudioException.Upstream("studio_unavailable", "The studio did not confirm the booking."),
            budget.Write);

        // The session is exactly what was asked for: the validated start, for the session type's length.
        var start = FromSiteClock(clock, zone);
        var end = FromSiteClock(clock.AddMinutes(appointment.Duration ?? type.DefaultTimeLength ?? 60), zone);
        return new AppointmentBookingResponse(_ids.ForAppointment(client.Id, appointment.Id ?? 0), typeId, locationId, appointment.StaffId ?? slot.Staff?.Id, start, end);
    }

    private static IReadOnlyList<int>? ResourceIdsOf(Availability a)
    {
        var ids = a.ResourceAvailabilities?.Select(r => r.ResourceId).Where(i => i != null).Select(i => i!.Value).Take(1).ToList();
        return ids is { Count: > 0 } ? ids : null;
    }

    private static bool IsCancelled(Appointment a) => a.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled
                                                       || a.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled;

    public async Task CancelAppointmentBooking(string userName, string bookingId, CancellationToken abort)
    {
        var clientId = ClientIdFor(userName);
        if (!_ids.TryParseAppointment(clientId, bookingId, out var appointmentId))
        {
            throw StudioException.NotFound("booking_not_found", "There is no such booking.");
        }

        using var budget = new Budget(abort);
        var today = await TodayAsync(budget.Read);
        Task<List<Appointment>> Appointments(CancellationToken ct) => _gateway.GetStaffAppointments(clientId,
            DateParam(today.AddDays(-LookupDaysBack)), EndOfDay(today.AddDays(LookupDaysAhead)), null, ct);

        var active = (await Appointments(budget.Read)).FirstOrDefault(a => a.Id == appointmentId && a.ClientId == clientId && !IsCancelled(a));
        if (active == null)
        {
            return; // no longer an active booking of this client: cancelled before
        }

        await _converge.Once<Appointment>($"cancel-appointment:{clientId}:{appointmentId}",
            async ct => (await Appointments(ct)).Any(a => a.Id == appointmentId && !IsCancelled(a)) ? null : new Appointment { Id = appointmentId },
            async ct =>
            {
                await _gateway.CancelAppointment(appointmentId, ct);
                return new Appointment { Id = appointmentId };
            }, budget.Write);
    }

    // ---- F5 trainers ------------------------------------------------------------------------------------------

    public async Task<TrainerListResponse> ListTrainers(CancellationToken abort)
    {
        using var budget = new Budget(abort);
        var staff = await _gateway.GetStaff(budget.Read);
        var trainers = staff.Select(s => new TrainerDto(
                s.Id, s.FirstName, s.LastName,
                s.Name ?? $"{s.FirstName} {s.LastName}".Trim(), s.DisplayName,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.Bio, s.ImageUrl, s.Active, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new TrainerListResponse(trainers.Count, trainers);
    }
}

/// <summary>A single cached value that is reloaded after its time to live; concurrent callers share one load.</summary>
internal sealed class AsyncTtl<T>
{
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;
    private readonly Func<CancellationToken, Task<T>> _load;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (T Value, DateTimeOffset Expires)? _cached;

    public AsyncTtl(TimeProvider time, TimeSpan ttl, Func<CancellationToken, Task<T>> load)
    {
        _time = time;
        _ttl = ttl;
        _load = load;
    }

    public async Task<T> GetAsync(CancellationToken ct)
    {
        if (_cached is { } c && _time.GetUtcNow() < c.Expires)
        {
            return c.Value;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cached is { } again && _time.GetUtcNow() < again.Expires)
            {
                return again.Value;
            }

            var value = await _load(ct).ConfigureAwait(false);
            _cached = (value, _time.GetUtcNow() + _ttl);
            return value;
        }
        finally
        {
            _gate.Release();
        }
    }
}
