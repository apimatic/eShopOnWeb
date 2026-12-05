using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features on top of Mindbody. Scoped: it uses the claim store (the app's own database).</summary>
public class StudioService
{
    private const int DefaultDays = 7;
    private const int MaxRangeDays = 366;

    private readonly MindbodyGateway _mb;
    private readonly StudioSiteFacts _site;
    private readonly StudioClaimStore _claims;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioSiteFacts site, StudioClaimStore claims, ILogger<StudioService> logger,
        TimeProvider? time = null)
    {
        _mb = mb;
        _site = site;
        _claims = claims;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    // ---------------------------------------------------------------- time helpers

    private static DateTimeOffset AtZone(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>Mindbody class and appointment times are site-local wall-clock times; the offset the SDK attaches is meaningless.</summary>
    private static DateTimeOffset FromSiteWall(DateTimeOffset? mindbodyTime, TimeZoneInfo zone) =>
        AtZone(mindbodyTime!.Value.DateTime, zone);

    private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private DateOnly TodayAtSite(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);

    private static DateTimeOffset MidnightAtSite(DateOnly day, TimeZoneInfo zone) => AtZone(day.ToDateTime(TimeOnly.MinValue), zone);

    public static DateOnly ParseDate(string? value, string name)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw StudioException.BadRequest($"'{name}' must be a date like 2026-05-31.");
        return date;
    }

    private static string ClientKey(string userName) => "client:" + userName.Trim().ToLowerInvariant();

    // ---------------------------------------------------------------- 1. classes

    private static bool Attendable(Class c, DateTimeOffset end, DateTimeOffset now) =>
        c.IsCanceled != true
        && c.Active != false
        && c.IsAvailable != false
        && end > now
        && !(c.WebCapacity is > 0 && (c.WebBooked ?? 0) >= c.WebCapacity)
        && c.WebCapacity != 0;

    public async Task<StudioClassesResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var today = TodayAtSite(zone);
        var start = from == null ? today : ParseDate(from, "from");
        var end = to == null ? (from == null ? today.AddDays(DefaultDays) : start.AddDays(DefaultDays)) : ParseDate(to, "to");
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxRangeDays)
            throw StudioException.BadRequest($"The range may span at most {MaxRangeDays} days.");

        var (classes, truncated) = await _mb.ReadAllAsync(
            (token, limit, offset, options, c) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = MidnightAtSite(start, zone),
                RequestEndDateTime = MidnightAtSite(end, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, options, c),
            r => r.Classes, r => r.PaginationResponse, ct);

        var now = _time.GetUtcNow();
        var response = new StudioClassesResponse { Truncated = truncated };
        foreach (var c in classes.Where(c => c.StartDateTime.HasValue && c.EndDateTime.HasValue).OrderBy(c => c.StartDateTime!.Value.DateTime))
        {
            var s = FromSiteWall(c.StartDateTime, zone);
            var e = FromSiteWall(c.EndDateTime, zone);
            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end || !Attendable(c, e, now))
                continue;
            response.Classes.Add(ToDto(c, s, e));
        }

        return response;
    }

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end) => new()
    {
        Id = c.Id ?? 0,
        Name = c.ClassDescription?.Name,
        StartTime = Iso(start),
        EndTime = Iso(end),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        TrainerName = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.WebCapacity.HasValue ? Math.Max(0, c.WebCapacity.Value - (c.WebBooked ?? 0)) : null
    };

    // ---------------------------------------------------------------- 2. session times

    private async Task<StudioSessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var type = (await _site.GetSessionTypesAsync(ct)).FirstOrDefault(t => t.Id == sessionTypeId);
        if (type == null)
            throw StudioException.BadRequest("Unknown session type.");
        if (type.Kind is "Class" or "Enrollment")
            throw StudioException.BadRequest("That session type is a class, not a one-to-one session.");
        return type;
    }

    /// <summary>Time-of-day starts a session type can be booked at (business hours and increments, not trainer availability).</summary>
    private async Task<List<TimeOnly>> GetStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _mb.ReadAsync((token, options, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId }
            }, options, c), ct);

        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes ?? new List<string>();
        var times = new SortedSet<TimeOnly>();
        foreach (var text in raw)
        {
            if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                times.Add(t);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                times.Add(TimeOnly.FromDateTime(dt.DateTime));
        }

        return times.ToList();
    }

    private static int LengthMinutes(StudioSessionType type, IReadOnlyList<TimeOnly> times)
    {
        if (type.LengthMinutes is > 0)
            return type.LengthMinutes.Value;
        var gap = int.MaxValue;
        for (var i = 1; i < times.Count; i++)
            gap = Math.Min(gap, (int)(times[i] - times[i - 1]).TotalMinutes);
        return gap is > 0 and < int.MaxValue ? gap : 30;
    }

    public async Task<StudioSlotsResponse> ListSlotsAsync(int sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        var start = ParseDate(from, "from");
        var end = ParseDate(to, "to");
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber >= MaxRangeDays)
            throw StudioException.BadRequest($"The range may span at most {MaxRangeDays} days.");

        var zone = await _site.GetZoneAsync(ct);
        var type = await RequireSessionTypeAsync(sessionTypeId, ct);
        var times = await GetStartTimesAsync(sessionTypeId, ct);
        var length = LengthMinutes(type, times);

        var response = new StudioSlotsResponse { SessionTypeId = sessionTypeId };
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var wall = day.ToDateTime(time);
                if (zone.IsInvalidTime(wall))
                    continue; // does not exist on the day the clocks jump forward
                var s = AtZone(wall, zone);
                var e = TimeZoneInfo.ConvertTime(s.AddMinutes(length), zone);
                response.Slots.Add(new StudioSlotDto { StartTime = Iso(s), EndTime = Iso(e) });
            }
        }

        return response;
    }

    // ---------------------------------------------------------------- client (created once from the eShop identity)

    private static (string First, string Last) DeriveNames(string email, StudioClientDetails details)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
        var first = !string.IsNullOrWhiteSpace(details.FirstName) ? details.FirstName.Trim() : parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = !string.IsNullOrWhiteSpace(details.LastName) ? details.LastName.Trim()
            : parts.Length > 1 ? Cap(parts[^1]) : first;
        return (first, last);
    }

    private async Task<string?> FindClientByEmailAsync(string email, CancellationToken ct, bool settle)
    {
        Task<GetClientsResponse> Call(string token, MindbodyPublicApi.Core.RequestOptions? options, CancellationToken c) =>
            _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestLimit = MindbodyGateway.PageSize
            }, options, c);

        var response = settle ? await _mb.SettleReadAsync(Call) : await _mb.ReadAsync(Call, ct);
        return response.Clients?
            .FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Id))?.Id;
    }

    private async Task<string> CreateClientAsync(string email, StudioClientDetails d, int? defaultLocation, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) missing.Add(name);
        }

        var homeLocationId = d.HomeLocationId ?? defaultLocation;
        if (homeLocationId == null) missing.Add("homeLocationId");
        Need(d.AddressLine1, "addressLine1");
        Need(d.City, "city");
        Need(d.State, "state");
        Need(d.PostalCode, "postalCode");
        Need(d.BirthDate, "birthDate");
        Need(d.MobilePhone, "mobilePhone");
        Need(d.ReferredBy, "referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("The first booking needs these client details: " + string.Join(", ", missing) + ".");

        var birth = ParseDate(d.BirthDate, "birthDate");
        if (birth > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) || birth.Year < 1900)
            throw StudioException.BadRequest("'birthDate' is not a possible date of birth.");

        var location = (await _site.GetLocationsAsync(ct)).FirstOrDefault(l => l.Id == homeLocationId);
        if (location == null)
            throw StudioException.BadRequest("Unknown home location.");

        var referral = (await _site.GetReferralTypesAsync(ct))
            .FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw StudioException.BadRequest("'referredBy' must be one of: " + string.Join(", ", await _site.GetReferralTypesAsync(ct)) + ".");

        var zone = await _site.GetZoneAsync(ct);
        var (first, last) = DeriveNames(email, d);
        var created = await _mb.WriteAsync((token, options, c) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            Body = new AddClientRequest
            {
                FirstName = first,
                LastName = last,
                Email = email,
                AddressLine1 = d.AddressLine1!.Trim(),
                City = d.City!.Trim(),
                State = d.State!.Trim(),
                PostalCode = d.PostalCode!.Trim(),
                BirthDate = MidnightAtSite(birth, zone),
                MobilePhone = d.MobilePhone!.Trim(),
                ReferredBy = referral,
                HomeLocation = new Location { Id = location.Id }
            }
        }, options, c), ct);

        if (string.IsNullOrEmpty(created.Client?.Id))
        {
            var reason = created.Errors?.FirstOrDefault()?.Message;
            throw StudioException.BadRequest(reason ?? "The studio could not create the client.");
        }

        return created.Client!.Id!;
    }

    /// <summary>The caller's Mindbody client id, created once on the first booking (claim -> create -> record).</summary>
    private async Task<string> EnsureClientAsync(string userName, StudioClientDetails details, int? defaultLocation, CancellationToken ct)
    {
        var email = ValidateEmail(userName);
        var key = ClientKey(email);
        var known = await _claims.GetDoneResultAsync(key, ct);
        if (known != null)
            return known;

        return await _claims.RunAsync(key,
            async c => await FindClientByEmailAsync(email, c, settle: false) ?? await CreateClientAsync(email, details, defaultLocation, c),
            async _ => await FindClientByEmailAsync(email, CancellationToken.None, settle: true),
            trustDone: true, ct);
    }

    private async Task<string> RequireExistingClientAsync(string userName, CancellationToken ct)
    {
        var known = await _claims.GetDoneResultAsync(ClientKey(ValidateEmail(userName)), ct);
        return known ?? throw StudioException.NotFound("There is no such booking.");
    }

    private static string ValidateEmail(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName) || !MailAddress.TryCreate(userName.Trim(), out var address) || address.Address != userName.Trim())
            throw StudioException.BadRequest("The signed-in identity is not an email address, so it cannot become a studio client.");
        return address.Address;
    }

    // ---------------------------------------------------------------- 3. book a class

    private async Task<(Class Class, DateTimeOffset Start, DateTimeOffset End)> FindClassAsync(int classId, bool asShopper,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayAtSite(zone);
        var (classes, _) = await _mb.ReadAllAsync(
            (token, limit, offset, options, c) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClassIds = new[] { classId },
                RequestStartDateTime = MidnightAtSite(today.AddDays(-1), zone),
                RequestEndDateTime = MidnightAtSite(today.AddDays(MaxRangeDays), zone),
                RequestLimit = limit,
                RequestOffset = offset
            }, options, c),
            r => r.Classes, r => r.PaginationResponse, ct);

        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime == null || cls.EndDateTime == null)
            throw StudioException.NotFound("There is no such class in the timetable.");
        var start = FromSiteWall(cls.StartDateTime, zone);
        var end = FromSiteWall(cls.EndDateTime, zone);
        if (cls.IsCanceled == true)
            throw StudioException.Conflict("That class has been cancelled.");
        if (asShopper && !Attendable(cls, end, _time.GetUtcNow()))
            throw StudioException.Conflict("That class cannot be booked.");
        return (cls, start, end);
    }

    private static bool IsCancelled(AppointmentStatus? status) =>
        status != null && (status == AppointmentStatus.Cancelled || status == AppointmentStatus.LateCancelled);

    private static bool IsCancelled(Status? status) =>
        status != null && (status == Status.Cancelled || status == Status.LateCancelled);

    private async Task<List<Visit>> GetVisitsAsync(string clientId, DateOnly from, DateOnly to, TimeZoneInfo zone, bool settle, CancellationToken ct)
    {
        Task<(List<Visit> Items, bool Truncated)> Read(bool s) => s
            ? ReadVisitsSettle(clientId, from, to, zone)
            : _mb.ReadAllAsync(
                (token, limit, offset, options, c) => _mb.Client.ClientApi.GetClientVisits(VisitsRequest(token, clientId, from, to, zone, limit, offset), options, c),
                r => r.Visits, r => r.PaginationResponse, ct);

        var (visits, truncated) = await Read(settle);
        if (truncated)
            throw new StudioException(503, "The studio's records are too large to check right now.");
        return visits;
    }

    private async Task<(List<Visit>, bool)> ReadVisitsSettle(string clientId, DateOnly from, DateOnly to, TimeZoneInfo zone)
    {
        var response = await _mb.SettleReadAsync((token, options, c) => _mb.Client.ClientApi.GetClientVisits(
            VisitsRequest(token, clientId, from, to, zone, MindbodyGateway.PageSize, 0), options, c));
        var total = response.PaginationResponse?.TotalResults ?? 0;
        var visits = response.Visits?.ToList() ?? new List<Visit>();
        return (visits, total > visits.Count);
    }

    private GetClientVisitsOperationRequest VisitsRequest(string token, string clientId, DateOnly from, DateOnly to, TimeZoneInfo zone,
        int limit, int offset) => new()
    {
        SiteId = _mb.SiteId,
        Authorization = token,
        RequestClientId = clientId,
        RequestStartDate = MidnightAtSite(from, zone),
        RequestEndDate = MidnightAtSite(to, zone),
        RequestLimit = limit,
        RequestOffset = offset
    };

    private async Task<StudioBookingResponse> BookClassCoreAsync(string userName, int classId, StudioClientDetails details, bool asShopper,
        CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var (cls, start, end) = await FindClassAsync(classId, asShopper, zone, ct);
        var clientId = await EnsureClientAsync(userName, details, cls.Location?.Id, ct);

        var classDay = DateOnly.FromDateTime(start.DateTime);
        async Task<string?> FindExistingBooking(CancellationToken _)
        {
            var visits = await GetVisitsAsync(clientId, classDay.AddDays(-1), classDay.AddDays(1), zone, settle: true, CancellationToken.None);
            return visits.FirstOrDefault(v => v.ClassId == classId && v.Id != null && !IsCancelled(v.AppointmentStatus))?.Id?
                .ToString(CultureInfo.InvariantCulture);
        }

        var bookingId = await _claims.RunAsync($"class:{clientId}:{classId}",
            async c =>
            {
                // already a place in this class (e.g. the claim table was lost): that booking is the answer
                var existing = await FindExistingBooking(c);
                if (existing != null)
                    return existing;
                var added = await _mb.WriteAsync((token, options, cc) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false }
                }, options, cc), c);
                if (added.Visit?.WaitlistEntryId != null)
                    throw StudioException.Conflict("The class is full; the shopper was not booked.");
                if (added.Visit?.Id == null)
                    throw new StudioException(502, "The studio did not confirm the booking.");
                return added.Visit.Id.Value.ToString(CultureInfo.InvariantCulture);
            },
            FindExistingBooking,
            trustDone: false, ct);

        return new StudioBookingResponse
        {
            Booking = new StudioBookingDto
            {
                BookingId = bookingId, Type = "class", ClassId = classId, LocationId = cls.Location?.Id,
                StartTime = Iso(start), EndTime = Iso(end)
            }
        };
    }

    public Task<StudioBookingResponse> BookClassAsync(string userName, StudioClassBookingRequest request, CancellationToken ct) =>
        BookClassCoreAsync(userName, request.ClassId, request, asShopper: true, ct);

    // ---------------------------------------------------------------- 6. front desk books a shopper

    public Task<StudioBookingResponse> BookClassForShopperAsync(string shopperUserName, StudioAdminClassBookingRequest request,
        CancellationToken ct) => BookClassCoreAsync(shopperUserName, request.ClassId, request, asShopper: false, ct);

    // ---------------------------------------------------------------- 3. book a one-to-one session

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, StudioAppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.StartTime == null)
            throw StudioException.BadRequest("'startTime' is required (ISO-8601 with its UTC offset).");

        var zone = await _site.GetZoneAsync(ct);
        var type = await RequireSessionTypeAsync(request.SessionTypeId, ct);
        if ((await _site.GetLocationsAsync(ct)).All(l => l.Id != request.LocationId))
            throw StudioException.BadRequest("Unknown location.");

        var startLocal = TimeZoneInfo.ConvertTime(request.StartTime.Value, zone);
        var wall = startLocal.DateTime;
        if (startLocal <= _time.GetUtcNow())
            throw StudioException.BadRequest("That time has already passed.");

        var times = await GetStartTimesAsync(request.SessionTypeId, ct);
        if (!times.Contains(TimeOnly.FromDateTime(wall)))
            throw StudioException.BadRequest("A session cannot start at that time.");
        var length = LengthMinutes(type, times);

        var day = DateOnly.FromDateTime(wall);
        var (availabilities, truncated) = await _mb.ReadAllAsync(
            (token, limit, offset, options, c) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { request.SessionTypeId },
                RequestLocationIds = new[] { request.LocationId },
                RequestStartDate = MidnightAtSite(day, zone),
                RequestEndDate = MidnightAtSite(day, zone),
                RequestLimit = limit,
                RequestOffset = offset
            }, options, c),
            r => r.Availabilities, r => r.PaginationResponse, ct);
        if (truncated)
            throw new StudioException(503, "The trainers' availability could not be read in full; try again.");

        // every trainer listed as free at that time; the first one the studio accepts gets the booking
        var candidates = availabilities
            .Where(a => a.StartDateTime != null && a.Staff?.Id != null
                        && (request.StaffId == null || a.Staff.Id == request.StaffId)
                        && a.StartDateTime.Value.DateTime <= wall
                        && wall <= (a.BookableEndDateTime?.DateTime ?? a.EndDateTime?.DateTime.AddMinutes(-length) ?? a.StartDateTime.Value.DateTime))
            .Select(a => a.Staff!.Id!.Value)
            .Distinct()
            .ToList();
        if (candidates.Count == 0)
            throw StudioException.Conflict("No trainer is free at that time.");
        long? bookedStaffId = candidates.Count == 1 ? candidates[0] : null;

        var clientId = await EnsureClientAsync(userName, request, request.LocationId, ct);
        var start = AtZone(wall, zone);
        var end = TimeZoneInfo.ConvertTime(start.AddMinutes(length), zone);
        var key = $"appt:{clientId}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";

        async Task<string?> FindExistingAppointment(CancellationToken _)
        {
            var found = await FindAppointmentsAsync(clientId, day, day, zone);
            var match = found.FirstOrDefault(a => a.SessionTypeId == request.SessionTypeId && a.StartDateTime != null
                                                  && a.StartDateTime.Value.DateTime == wall && !IsCancelled(a.Status) && a.Id != null);
            if (match != null)
                bookedStaffId = match.StaffId ?? bookedStaffId;
            return match?.Id?.ToString(CultureInfo.InvariantCulture);
        }

        var bookingId = await _claims.RunAsync(key,
            async c =>
            {
                var existing = await FindExistingAppointment(c);
                if (existing != null)
                    return existing;
                AddAppointmentResponse? added = null;
                StudioException? refused = null;
                foreach (var staffId in candidates)
                {
                    try
                    {
                        added = await _mb.WriteAsync((token, options, cc) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = _mb.SiteId,
                            Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = request.LocationId,
                                SessionTypeId = request.SessionTypeId,
                                StaffId = staffId,
                                // Mindbody reads this field as the site's wall-clock time and only accepts it that way:
                                // a real offset (-08:00) or Z makes it convert the instant and refuse the slot (checked against the sandbox).
                                StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                                EndDateTime = new DateTimeOffset(wall.AddMinutes(length), TimeSpan.Zero),
                                SendEmail = false
                            }
                        }, options, cc), c);
                        bookedStaffId = staffId;
                        break;
                    }
                    catch (StudioException ex) when (!ex.OutcomeUnknown && ex.StatusCode is >= 400 and < 500)
                    {
                        refused = ex; // this trainer cannot take it (e.g. not an instructor for the service): try the next
                    }
                }

                if (added == null)
                    throw refused ?? new StudioException(502, "The studio did not confirm the booking.");
                if (added.Appointment?.Id == null)
                    throw new StudioException(502, "The studio did not confirm the booking.");
                return added.Appointment.Id.Value.ToString(CultureInfo.InvariantCulture);
            },
            FindExistingAppointment,
            trustDone: false, ct);

        return new StudioBookingResponse
        {
            Booking = new StudioBookingDto
            {
                BookingId = bookingId, Type = "appointment", SessionTypeId = request.SessionTypeId, LocationId = request.LocationId,
                TrainerId = bookedStaffId, StartTime = Iso(start), EndTime = Iso(end)
            }
        };
    }

    private async Task<List<Appointment>> FindAppointmentsAsync(string clientId, DateOnly from, DateOnly to, TimeZoneInfo zone)
    {
        var response = await _mb.SettleReadAsync((token, options, c) => _mb.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = MidnightAtSite(from, zone),
                RequestEndDate = MidnightAtSite(to, zone),
                RequestLimit = MindbodyGateway.PageSize
            }, options, c));
        if ((response.PaginationResponse?.TotalResults ?? 0) > (response.Appointments?.Count ?? 0))
            throw new StudioException(503, "The studio's records are too large to check right now.");
        return response.Appointments?.ToList() ?? new List<Appointment>();
    }

    // ---------------------------------------------------------------- 4. cancel

    public async Task<StudioCancelResponse> CancelClassBookingAsync(string userName, string bookingId, CancellationToken ct)
    {
        if (!long.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var visitId))
            throw StudioException.NotFound("There is no such booking.");
        var clientId = await RequireExistingClientAsync(userName, ct);
        // a repeat of a cancel that already took effect (the app sends it again when it got no answer) is a success
        if (await _claims.GetDoneResultAsync($"cancelclass:{clientId}:{visitId}", ct) != null)
            return new StudioCancelResponse { BookingId = bookingId };
        var zone = await _site.GetZoneAsync(ct);
        var today = TodayAtSite(zone);

        var visits = await GetVisitsAsync(clientId, today.AddDays(-MaxRangeDays), today.AddDays(MaxRangeDays), zone, settle: false, ct);
        // only the caller's own client was asked for, so a booking that is not in this list is not theirs
        var visit = visits.FirstOrDefault(v => v.Id == visitId && v.ClassId != null);
        if (visit == null)
            throw StudioException.NotFound("There is no such booking.");
        var response = new StudioCancelResponse { BookingId = bookingId };
        if (IsCancelled(visit.AppointmentStatus))
            return response; // an earlier request (or retry) already cancelled it

        var classId = visit.ClassId!.Value;
        var visitDay = visit.StartDateTime != null ? DateOnly.FromDateTime(visit.StartDateTime.Value.DateTime) : today;
        await _claims.RunAsync($"cancelclass:{clientId}:{visitId}",
            async c =>
            {
                await _mb.WriteAsync((token, options, cc) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = classId,
                        ClientId = clientId,
                        VisitId = visitId <= int.MaxValue ? (int)visitId : null,
                        SendEmail = false
                    }
                }, options, cc), c);
                return "cancelled";
            },
            async _ =>
            {
                var again = await GetVisitsAsync(clientId, visitDay.AddDays(-1), visitDay.AddDays(1), zone, settle: true, CancellationToken.None);
                var v = again.FirstOrDefault(x => x.Id == visitId);
                return v == null || IsCancelled(v.AppointmentStatus) ? "cancelled" : null;
            },
            trustDone: false, ct);

        // the place is free again: the same class can be booked anew
        await _claims.ReleaseAsync($"class:{clientId}:{classId}");
        return response;
    }

    public async Task<StudioCancelResponse> CancelAppointmentBookingAsync(string userName, string bookingId, CancellationToken ct)
    {
        if (!int.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var appointmentId))
            throw StudioException.NotFound("There is no such booking.");
        var clientId = await RequireExistingClientAsync(userName, ct);
        if (await _claims.GetDoneResultAsync($"cancelappt:{clientId}:{appointmentId}", ct) != null)
            return new StudioCancelResponse { BookingId = bookingId };
        var zone = await _site.GetZoneAsync(ct);
        var today = TodayAtSite(zone);

        var found = await _mb.ReadAsync((token, options, c) => _mb.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestAppointmentIds = new[] { appointmentId },
                RequestClientId = clientId,
                RequestStartDate = MidnightAtSite(today.AddDays(-MaxRangeDays), zone),
                RequestEndDate = MidnightAtSite(today.AddDays(MaxRangeDays), zone),
                RequestLimit = MindbodyGateway.PageSize
            }, options, c), ct);
        var appointment = found.Appointments?.FirstOrDefault(a => a.Id == appointmentId && a.ClientId == clientId);
        if (appointment == null)
            throw StudioException.NotFound("There is no such booking.");
        var response = new StudioCancelResponse { BookingId = bookingId };
        if (IsCancelled(appointment.Status))
            return response;

        await _claims.RunAsync($"cancelappt:{clientId}:{appointmentId}",
            async c =>
            {
                await _mb.WriteAsync((token, options, cc) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false }
                }, options, cc), c);
                return "cancelled";
            },
            async _ =>
            {
                var again = await _mb.SettleReadAsync((token, options, c) => _mb.Client.AppointmentApi.GetStaffAppointments(
                    new GetStaffAppointmentsOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        RequestAppointmentIds = new[] { appointmentId },
                        RequestClientId = clientId,
                        RequestStartDate = MidnightAtSite(today.AddDays(-MaxRangeDays), zone),
                        RequestEndDate = MidnightAtSite(today.AddDays(MaxRangeDays), zone)
                    }, options, c));
                var a = again.Appointments?.FirstOrDefault(x => x.Id == appointmentId);
                return a == null || IsCancelled(a.Status) ? "cancelled" : null;
            },
            trustDone: false, ct);

        if (appointment.SessionTypeId != null && appointment.StartDateTime != null)
        {
            var start = FromSiteWall(appointment.StartDateTime, zone);
            await _claims.ReleaseAsync($"appt:{clientId}:{appointment.SessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}");
        }

        return response;
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<StudioTrainersResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated) = await _mb.ReadAllAsync(
            (token, limit, offset, options, c) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, options, c),
            r => r.StaffMembers, r => r.PaginationResponse, ct);

        var response = new StudioTrainersResponse { Truncated = truncated };
        response.Trainers.AddRange(staff
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .Select(s => new StudioTrainerDto
            {
                Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, Name = s.Name, DisplayName = s.DisplayName,
                Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Active = s.Active, ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor
            }));
        return response;
    }
}
