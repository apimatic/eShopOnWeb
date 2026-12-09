using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity.Studio;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features on top of Mindbody. Every refusal is a <see cref="StudioException"/> carrying a 4xx/5xx and a reason.</summary>
public sealed class StudioService
{
    private const int MaxRangeDays = 366;
    // Longer than the total call budget, so a claim this old is not a call still in flight.
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WaitForOther = TimeSpan.FromSeconds(12);

    private readonly MindbodyGateway _mb;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, AppIdentityDbContext db, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _logger = logger;
    }

    // ------------------------------------------------------------------ time helpers

    /// <summary>Mindbody sends site-local wall-clock times with no offset; the SDK attaches this host's offset. Only the wall clock is real.</summary>
    private static DateTime Wall(DateTimeOffset? value) => DateTime.SpecifyKind(value!.Value.DateTime, DateTimeKind.Unspecified);

    private static DateTimeOffset InSite(TimeZoneInfo tz, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(wall))
            wall = wall.AddHours(1);   // a wall time skipped by the clock change
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall));
    }

    private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>A query date is sent as site-local midnight (or end of day) with the site's offset: the provider converts an offset-bearing date-time to the site's zone, so any other offset can land on the wrong day.</summary>
    private static DateTimeOffset QueryDate(TimeZoneInfo tz, DateOnly date, bool endOfDay = false) =>
        InSite(tz, date.ToDateTime(endOfDay ? new TimeOnly(23, 59, 59) : TimeOnly.MinValue));

    private static DateOnly Today(TimeZoneInfo tz) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);

    /// <summary>The store refused a second insert of one key (SQL Server raises DbUpdateException, the in-memory store an ArgumentException).</summary>
    private static bool IsKeyConflict(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    private static string NormalizeUser(string userName) => userName.Trim().ToUpperInvariant();

    private static string DeterministicId(params object?[] parts)
    {
        var text = string.Join("|", parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    // ------------------------------------------------------------------ 1. classes

    public async Task<StudioList<StudioClassItem>> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var tz = await _mb.GetSiteTimeZoneAsync(ct);
        var (start, end) = ResolveRange(tz, from, to, defaultDays: 7);
        var (classes, partial) = await ReadClassesAsync(tz, start, end, null, ct);

        var nowWall = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime;
        var items = classes
            .Where(c => c.StartDateTime != null && c.EndDateTime != null && c.Id != null)
            .Where(c => IsAttendable(c, nowWall))
            .Where(c => { var d = DateOnly.FromDateTime(Wall(c.StartDateTime)); return d >= start && d <= end; })
            .OrderBy(c => Wall(c.StartDateTime))
            .Select(c => ToItem(c, tz))
            .ToList();
        return new StudioList<StudioClassItem>(items, partial);
    }

    private static bool IsAttendable(Class c, DateTime nowWall)
    {
        if (c.IsCanceled == true || c.Active == false)
            return false;
        if (Wall(c.StartDateTime) <= nowWall)
            return false;
        if (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity)
            return false;
        if (c.WebCapacity == 0 || (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity))
            return false;   // no place left to book online
        return true;
    }

    private static StudioClassItem ToItem(Class c, TimeZoneInfo tz)
    {
        int? spots = null;
        if (c.WebCapacity is > 0) spots = Math.Max(0, c.WebCapacity.Value - (c.WebBooked ?? 0));
        else if (c.MaxCapacity is > 0) spots = Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0));
        return new StudioClassItem(
            c.Id!.Value, c.ClassDescription?.Name,
            Iso(InSite(tz, Wall(c.StartDateTime))), Iso(InSite(tz, Wall(c.EndDateTime))),
            c.Location?.Id, c.Location?.Name, c.Staff?.Name, spots);
    }

    private (DateOnly Start, DateOnly End) ResolveRange(TimeZoneInfo tz, string? from, string? to, int defaultDays)
    {
        DateOnly start, end;
        if (string.IsNullOrWhiteSpace(from)) start = Today(tz);
        else if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
            throw new StudioException(400, "'from' must be a date written yyyy-MM-dd.");
        if (string.IsNullOrWhiteSpace(to)) end = start.AddDays(defaultDays);
        else if (!DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
            throw new StudioException(400, "'to' must be a date written yyyy-MM-dd.");
        if (end < start)
            throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxRangeDays)
            throw new StudioException(400, $"The range may not be longer than {MaxRangeDays} days.");
        return (start, end);
    }

    private Task<(List<Class> Items, bool Partial)> ReadClassesAsync(TimeZoneInfo tz, DateOnly start, DateOnly end, IReadOnlyList<int>? classIds, CancellationToken ct) =>
        _mb.ReadAllAsync<Class>(async (limit, offset) =>
        {
            var r = await _mb.CallAsync((t, o, c) => _mb.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestStartDateTime = QueryDate(tz, start),
                RequestEndDateTime = QueryDate(tz, end, endOfDay: true),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = classIds == null ? true : null,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), false, ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    // ------------------------------------------------------------------ 2. session times

    public async Task<StudioList<StudioSlotItem>> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId == null)
            throw new StudioException(400, "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw new StudioException(400, "'from' and 'to' are required dates written yyyy-MM-dd.");
        var tz = await _mb.GetSiteTimeZoneAsync(ct);
        var (start, end) = ResolveRange(tz, from, to, 0);

        var type = await FindSessionTypeAsync(sessionTypeId.Value, ct);
        var minutes = type.DefaultTimeLength;
        if (minutes is not > 0)
            throw new StudioException(422, "This session type has no set length, so no end times can be given.");

        var response = await _mb.CallAsync((t, o, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestSessionTypeIds = new List<int> { sessionTypeId.Value },
            }, o, c), false, ct);

        // The per-type list is the complete set (the merged list is the paged one).
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? new List<string>();
        var times = new List<TimeOnly>();
        foreach (var text in raw)
        {
            if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod))
                times.Add(tod);
            else
                _logger.LogWarning("A session start time in an unexpected format was skipped");
        }
        times = times.Distinct().OrderBy(x => x).ToList();

        var items = new List<StudioSlotItem>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var wall = day.ToDateTime(tod);
                if (tz.IsInvalidTime(wall))
                    continue;   // this wall time does not exist on a clock-change day
                var startAt = InSite(tz, wall);
                items.Add(new StudioSlotItem(Iso(startAt), Iso(startAt.AddMinutes(minutes.Value))));
            }
        }
        return new StudioList<StudioSlotItem>(items, false);
    }

    private async Task<SessionType> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var types = await _mb.GetSessionTypesAsync(ct);
            var type = types.FirstOrDefault(x => x.Id == id && x.Type?.ToString() == "Appointment");
            if (type != null) return type;
            if (pass == 0) _mb.ForgetReferenceData();   // the list may be stale: look once more before refusing
        }
        throw new StudioException(404, "The studio does not offer that session type.");
    }

    // ------------------------------------------------------------------ studio client (once per eShop user)

    private async Task<StudioClientRecord> EnsureClientAsync(string userName, StudioProfileRequest? profile, CancellationToken ct)
    {
        var key = NormalizeUser(userName);
        var row = await _db.StudioClients.FindAsync(new object[] { key }, ct);
        if (row?.State == StudioClientStates.Created)
            return row;

        if (row == null)
        {
            var details = await ValidateProfileAsync(userName, profile, ct);
            row = new StudioClientRecord
            {
                UserKey = key,
                State = StudioClientStates.Creating,
                FirstName = details.First,
                LastName = details.Last,
                Email = details.Email,
                HomeLocationId = details.HomeLocationId,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
            };
            _db.StudioClients.Add(row);
            try
            {
                // The primary key is the claim: only one of several concurrent or repeated requests gets to create the client.
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsKeyConflict(ex))
            {
                _db.ChangeTracker.Clear();
                return await WaitForClientAsync(key, ct);
            }
            return await CreateProviderClientAsync(row, details, ct);
        }

        return await WaitForClientAsync(key, ct);
    }

    private async Task<StudioClientRecord> WaitForClientAsync(string key, CancellationToken ct)
    {
        var until = DateTime.UtcNow + WaitForOther;
        while (true)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FindAsync(new object[] { key }, ct);
            if (row == null)
                throw new StudioException(503, "The studio account could not be set up just now; please try again.");
            if (row.State == StudioClientStates.Created)
                return row;
            if (DateTime.UtcNow - row.UpdatedUtc > StaleClaim)
            {
                var recovered = await RecoverClientAsync(row, ct);
                if (recovered != null) return recovered;
                throw new StudioException(503, "The studio account could not be set up just now; please try again.");
            }
            if (DateTime.UtcNow > until)
                throw new StudioException(409, "Your studio account is being set up; please try again in a moment.");
            await Task.Delay(300, ct);
        }
    }

    private sealed record ClientDetails(string First, string Last, string Email, int HomeLocationId,
        string Address, string City, string State, string Postal, DateOnly Birth, string Mobile, string Referred);

    private async Task<ClientDetails> ValidateProfileAsync(string userName, StudioProfileRequest? p, CancellationToken ct)
    {
        var problems = new List<string>();
        if (p == null)
            throw new StudioException(400, "The first booking needs the new-client details: profile.homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referredBy.");

        if (string.IsNullOrWhiteSpace(p.AddressLine1)) problems.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p.City)) problems.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) problems.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) problems.Add("postalCode");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) problems.Add("mobilePhone");

        DateOnly birth = default;
        if (string.IsNullOrWhiteSpace(p.BirthDate)
            || !DateOnly.TryParseExact(p.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out birth)
            || birth > DateOnly.FromDateTime(DateTime.UtcNow) || birth.Year < 1900)
            problems.Add("birthDate (yyyy-MM-dd)");

        var email = userName.Contains('@') ? userName.Trim() : p.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@')) problems.Add("email");

        if (p.HomeLocationId == null) problems.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.ReferredBy)) problems.Add("referredBy");
        if (problems.Count > 0)
            throw new StudioException(400, "Missing or invalid new-client details: " + string.Join(", ", problems) + ".");

        // values that must be ones the studio offers
        if (!await IsOfferedAsync(async () => (await _mb.GetLocationsAsync(ct)).Any(l => l.Id == p.HomeLocationId), ct))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        string? referred = null;
        if (!await IsOfferedAsync(async () =>
            {
                referred = (await _mb.GetReferralTypesAsync(ct)).FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
                return referred != null;
            }, ct))
            throw new StudioException(400, "referredBy is not one of the studio's referral choices.");

        var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
        var first = string.IsNullOrWhiteSpace(p.FirstName) ? local : p.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(p.LastName) ? "Shopper" : p.LastName.Trim();
        return new ClientDetails(first, last, email!, p.HomeLocationId!.Value, p.AddressLine1!.Trim(), p.City!.Trim(), p.State!.Trim(),
            p.PostalCode!.Trim(), birth, p.MobilePhone!.Trim(), referred!);
    }

    /// <summary>Checks a value against a cached list; a miss forces one fresh read before the value is refused.</summary>
    private async Task<bool> IsOfferedAsync(Func<Task<bool>> check, CancellationToken ct)
    {
        if (await check()) return true;
        _mb.ForgetReferenceData();
        return await check();
    }

    private async Task<StudioClientRecord> CreateProviderClientAsync(StudioClientRecord row, ClientDetails d, CancellationToken ct)
    {
        try
        {
            var response = await _mb.CallAsync((t, o, c) => _mb.Client.ClientApi.AddClient(new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                Body = new AddClientRequest
                {
                    FirstName = d.First,
                    LastName = d.Last,
                    Email = d.Email,
                    AddressLine1 = d.Address,
                    City = d.City,
                    State = d.State,
                    PostalCode = d.Postal,
                    BirthDate = new DateTimeOffset(d.Birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.Mobile,
                    ReferredBy = d.Referred,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                },
            }, o, c), write: true, ct, asStaff: false);

            // "PartialSuccess" still created the client: never create it twice.
            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(503, "The studio system answered without the new client.", outcomeUnknown: true);
            row.MindbodyClientId = id;
            row.State = StudioClientStates.Created;
            row.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            return row;
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The provider may have created the client: settle it here by looking it up, before answering.
            var settled = await RecoverClientAsync(row, ct);
            if (settled != null) return settled;
            throw new StudioException(503, "The studio account could not be set up just now; please try again.", ex);
        }
        catch (StudioException ex)
        {
            // The provider refused: release the claim so a corrected request can try again.
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            if (ex.Status == 422 && ex.Reason.Contains("exist", StringComparison.OrdinalIgnoreCase))
                throw new StudioException(409, ex.Reason, ex);
            throw;
        }
    }

    /// <summary>Settles a claim whose outcome is unknown by asking Mindbody whether the client exists.</summary>
    private async Task<StudioClientRecord?> RecoverClientAsync(StudioClientRecord row, CancellationToken ct)
    {
        try
        {
            var found = await _mb.CallAsync((t, o, c) => _mb.Client.ClientApi.GetClientDuplicates(
                new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    RequestFirstName = row.FirstName,
                    RequestLastName = row.LastName,
                    RequestEmail = row.Email,
                }, o, c), false, ct);
            var id = found.ClientDuplicates?.FirstOrDefault()?.Id;
            if (!string.IsNullOrWhiteSpace(id))
            {
                // Adopted only because our own claim exists: this client is the one we asked for.
                _db.ChangeTracker.Clear();
                var current = await _db.StudioClients.FindAsync(new object[] { row.UserKey }, CancellationToken.None) ?? row;
                current.MindbodyClientId = id;
                current.State = StudioClientStates.Created;
                current.UpdatedUtc = DateTime.UtcNow;
                if (_db.Entry(current).State == EntityState.Detached) _db.StudioClients.Add(current);
                await _db.SaveChangesAsync(CancellationToken.None);
                return current;
            }
            // Not there: the write did not land. Release the claim so the next attempt starts clean.
            _db.ChangeTracker.Clear();
            var stale = await _db.StudioClients.FindAsync(new object[] { row.UserKey }, CancellationToken.None);
            if (stale != null && stale.State == StudioClientStates.Creating)
            {
                _db.StudioClients.Remove(stale);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            return null;
        }
        catch (StudioException)
        {
            // Could not look it up either: it stays "Creating"; the next request settles it (see WaitForClientAsync).
            _logger.LogWarning("Studio client creation outcome is still unknown");
            return null;
        }
    }

    // ------------------------------------------------------------------ 3. book

    public async Task<StudioBookingResult> BookClassAsync(string userName, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId == null)
            throw new StudioException(400, "'classId' is required.");
        return await BookClassCoreAsync(userName, request.ClassId.Value, request.Profile, admin: false, ct);
    }

    public async Task<StudioBookingResult> BookClassForShopperAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw new StudioException(400, "'shopper' is required.");
        if (request.ClassId == null)
            throw new StudioException(400, "'classId' is required.");
        return await BookClassCoreAsync(request.Shopper!, request.ClassId.Value, null, admin: true, ct);
    }

    private async Task<StudioBookingResult> BookClassCoreAsync(string userName, int classId, StudioProfileRequest? profile, bool admin, CancellationToken ct)
    {
        var tz = await _mb.GetSiteTimeZoneAsync(ct);
        var key = NormalizeUser(userName);
        var bookingId = DeterministicId("class", key, classId);

        // A repeated request for a place already held answers the same success, even if the class has filled up since.
        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingId == bookingId, ct);
        if (existing?.State == StudioBookingStates.Booked)
            return ToResult(existing, tz);

        // An administrator can only place a shopper who already has a studio account; say so before looking at the timetable.
        var adminClient = admin ? await RequireClientAsync(key, ct) : null;
        var cls = await FindClassAsync(classId, admin, tz, ct);
        var client = adminClient ?? await EnsureClientAsync(userName, profile, ct);

        var (row, claimed) = await ClaimBookingAsync(bookingId, tz, () => new StudioBookingRecord
        {
            BookingId = bookingId,
            Kind = "class",
            UserKey = key,
            MindbodyClientId = client.MindbodyClientId!,
            ClassId = classId,
            StartUtc = InSite(tz, Wall(cls.StartDateTime)).UtcDateTime,
            EndUtc = InSite(tz, Wall(cls.EndDateTime)).UtcDateTime,
            LocationId = cls.Location?.Id,
        }, ct);
        if (!claimed)
            return ToResult(row, tz);

        try
        {
            var response = await _mb.CallAsync((t, o, c) => _mb.Client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                Body = new AddClientToClassRequest { ClientId = client.MindbodyClientId!, ClassId = classId },
            }, o, c), write: true, ct);

            if (response.Visit?.WaitlistEntryId != null)
                throw new StudioException(409, "The class is full.");
            row.VisitId = response.Visit?.Id;
            await SetBookingStateAsync(row, StudioBookingStates.Booked);
            return ToResult(row, tz);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            if (await SettleBookingAsync(row, tz, ct) && row.State == StudioBookingStates.Booked)
                return ToResult(row, tz);
            throw new StudioException(503, "The booking could not be confirmed just now; please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<Class> FindClassAsync(int classId, bool admin, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = Today(tz);
        var (items, partial) = await ReadClassesAsync(tz, today.AddDays(-1), today.AddDays(MaxRangeDays), new List<int> { classId }, ct);
        var cls = items.FirstOrDefault(c => c.Id == classId && c.StartDateTime != null && c.EndDateTime != null);
        if (cls == null)
        {
            if (partial) throw new StudioException(503, "The timetable could not be read in full just now; please try again.");
            throw new StudioException(404, "There is no such class in the timetable.");
        }
        if (cls.IsCanceled == true)
            throw new StudioException(409, "The class has been cancelled.");
        var nowWall = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime;
        if (admin)
        {
            if (cls.MaxCapacity is > 0 && cls.TotalBooked >= cls.MaxCapacity)
                throw new StudioException(409, "The class is full.");
            if (Wall(cls.EndDateTime) <= nowWall)
                throw new StudioException(409, "The class has already taken place.");
            return cls;
        }
        if (cls.Active == false || Wall(cls.StartDateTime) <= nowWall)
            throw new StudioException(409, "The class is not open for booking.");
        if (!IsAttendable(cls, nowWall))
            throw new StudioException(409, "The class is full.");
        return cls;
    }

    private async Task<StudioClientRecord> RequireClientAsync(string key, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserKey == key, ct);
        if (row?.State != StudioClientStates.Created || string.IsNullOrEmpty(row.MindbodyClientId))
            throw new StudioException(409, "That shopper has no studio account yet; it is created when they make their first booking.");
        return row;
    }

    public async Task<StudioBookingResult> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        var missing = new List<string>();
        if (request.SessionTypeId == null) missing.Add("sessionTypeId");
        if (request.LocationId == null) missing.Add("locationId");
        if (request.StaffId == null) missing.Add("staffId");
        if (string.IsNullOrWhiteSpace(request.StartTime)) missing.Add("startTime");
        if (missing.Count > 0)
            throw new StudioException(400, "Required: " + string.Join(", ", missing) + ".");
        if (!DateTimeOffset.TryParse(request.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var requested)
            || !request.StartTime!.Contains(':') || !(request.StartTime.EndsWith('Z') || request.StartTime.LastIndexOfAny(new[] { '+', '-' }) > 10))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with its UTC offset, e.g. 2026-12-15T09:00:00-08:00.");

        var tz = await _mb.GetSiteTimeZoneAsync(ct);
        var startSite = TimeZoneInfo.ConvertTime(requested, tz);
        var wall = DateTime.SpecifyKind(startSite.DateTime, DateTimeKind.Unspecified);
        var key = NormalizeUser(userName);
        var bookingId = DeterministicId("appt", key, request.SessionTypeId, request.LocationId, request.StaffId, startSite.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingId == bookingId, ct);
        if (existing?.State == StudioBookingStates.Booked)
            return ToResult(existing, tz);

        var type = await FindSessionTypeAsync(request.SessionTypeId!.Value, ct);
        if (!await IsOfferedAsync(async () => (await _mb.GetLocationsAsync(ct)).Any(l => l.Id == request.LocationId), ct))
            throw new StudioException(404, "The studio does not have that location.");
        await RequireBookableAsync(tz, request.SessionTypeId.Value, request.LocationId!.Value, request.StaffId!.Value, wall, ct);

        var client = await EnsureClientAsync(userName, request.Profile, ct);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength!.Value : 60;
        var startUtc = startSite.UtcDateTime;

        var (row, claimed) = await ClaimBookingAsync(bookingId, tz, () => new StudioBookingRecord
        {
            BookingId = bookingId,
            Kind = "appointment",
            UserKey = key,
            MindbodyClientId = client.MindbodyClientId!,
            SessionTypeId = request.SessionTypeId,
            LocationId = request.LocationId,
            StaffId = request.StaffId,
            StartUtc = startUtc,
            EndUtc = startUtc.AddMinutes(length),
        }, ct);
        if (!claimed)
            return ToResult(row, tz);

        try
        {
            var response = await _mb.CallAsync((t, o, c) => _mb.Client.AppointmentApi.AddAppointment(new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                Body = new AddAppointmentRequest
                {
                    ClientId = client.MindbodyClientId!,
                    LocationId = request.LocationId!.Value,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = request.StaffId,
                    StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                    PartnerExternalId = bookingId,   // a tag only: it lets the reconcile recognise this write
                },
            }, o, c), write: true, ct, asStaff: false);   // the shopper acts for themselves (consumer mode)

            row.AppointmentId = response.Appointment?.Id;
            if (row.AppointmentId == null)
                throw new StudioException(503, "The studio system answered without the booking.", outcomeUnknown: true);
            await SetBookingStateAsync(row, StudioBookingStates.Booked);
            return ToResult(row, tz);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            if (await SettleBookingAsync(row, tz, ct) && row.State == StudioBookingStates.Booked)
                return ToResult(row, tz);
            throw new StudioException(503, "The booking could not be confirmed just now; please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task RequireBookableAsync(TimeZoneInfo tz, int sessionTypeId, int locationId, long staffId, DateTime wall, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var (items, partial) = await _mb.ReadAllAsync<Availability>(async (limit, offset) =>
        {
            var r = await _mb.CallAsync((t, o, c) => _mb.Client.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    RequestSessionTypeIds = new List<int> { sessionTypeId },
                    RequestLocationIds = new List<int> { locationId },
                    RequestStaffIds = new List<long> { staffId },
                    RequestStartDate = QueryDate(tz, day),
                    RequestEndDate = QueryDate(tz, day),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, o, c), false, ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

        // Availability times are site-local wall time, like every other time Mindbody sends here.
        var ok = items.Any(a => a.Staff?.Id == staffId && a.StartDateTime != null
            && Wall(a.StartDateTime) <= wall
            && wall <= Wall(a.BookableEndDateTime ?? a.EndDateTime));
        if (!ok)
        {
            if (partial) throw new StudioException(503, "Availability could not be read in full just now; please try again.");
            throw new StudioException(409, "That trainer is not available for this session at that time.");
        }
    }

    // ------------------------------------------------------------------ booking claims

    /// <summary>
    /// Claim, then act: a row keyed by the deterministic booking id is inserted before Mindbody is called, so a second
    /// caller (retry, double tap, admin and shopper together) is stopped by the key. Returns claimed=false when the place is already held.
    /// </summary>
    private async Task<(StudioBookingRecord Row, bool Claimed)> ClaimBookingAsync(string bookingId, TimeZoneInfo tz, Func<StudioBookingRecord> create, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + WaitForOther;
        var inserted = false;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FindAsync(new object[] { bookingId }, ct);
            if (row == null)
            {
                if (inserted) throw new StudioException(503, "Please try again.");
                var fresh = create();
                fresh.State = StudioBookingStates.Booking;
                fresh.UpdatedUtc = DateTime.UtcNow;
                _db.StudioBookings.Add(fresh);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (fresh, true);
                }
                catch (Exception ex) when (IsKeyConflict(ex))
                {
                    inserted = false;   // someone else got the key first: look at what they did
                    continue;
                }
            }

            switch (row.State)
            {
                case StudioBookingStates.Booked:
                    return (row, false);
                case StudioBookingStates.Cancelled:
                    {
                        // The place was given up earlier: take it over again. Only one caller wins the state change.
                        var template = create();
                        row.State = StudioBookingStates.Booking;
                        row.MindbodyClientId = template.MindbodyClientId;
                        row.StartUtc = template.StartUtc;
                        row.EndUtc = template.EndUtc;
                        row.VisitId = null;
                        row.AppointmentId = null;
                        row.UpdatedUtc = DateTime.UtcNow;
                        try
                        {
                            await _db.SaveChangesAsync(ct);
                            return (row, true);
                        }
                        catch (Exception ex) when (ex is DbUpdateConcurrencyException or DbUpdateException)
                        {
                            continue;
                        }
                    }
                default:
                    // Booking / Cancelling / Unknown: someone else is mid-way, or an earlier call's result is not known.
                    if (row.State == StudioBookingStates.Unknown || DateTime.UtcNow - row.UpdatedUtc > StaleClaim)
                    {
                        await SettleBookingAsync(row, tz, ct);
                        continue;
                    }
                    if (DateTime.UtcNow > deadline)
                        throw new StudioException(409, "This booking is already being processed; please try again in a moment.");
                    await Task.Delay(400, ct);
                    attempt--;
                    continue;
            }
        }
        throw new StudioException(409, "This booking is already being processed; please try again in a moment.");
    }

    private async Task SetBookingStateAsync(StudioBookingRecord row, string state)
    {
        row.State = state;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>The provider refused: give the claim back so the shopper (or a retry) can try again.</summary>
    private async Task ReleaseAsync(StudioBookingRecord row)
    {
        if (row.State == StudioBookingStates.Cancelling)
            await SetBookingStateAsync(row, StudioBookingStates.Booked);
        else
            await SetBookingStateAsync(row, StudioBookingStates.Cancelled);
    }

    /// <summary>
    /// Settles a row whose provider call has an unknown outcome by re-reading the provider.
    /// Returns true when it could be settled (the row then holds the final state); false leaves it as Unknown.
    /// </summary>
    private async Task<bool> SettleBookingAsync(StudioBookingRecord row, TimeZoneInfo tz, CancellationToken ct)
    {
        try
        {
            // Whether the place was being taken or given up, what matters is whether the provider holds it now.
            var held = await ProviderHoldsPlaceAsync(row, tz, ct);
            await SetBookingStateAsync(row, held ? StudioBookingStates.Booked : StudioBookingStates.Cancelled);
            return true;
        }
        catch (StudioException)
        {
            _logger.LogWarning("Booking {BookingId} outcome is still unknown", row.BookingId);
            if (row.State != StudioBookingStates.Unknown)
                await SetBookingStateAsync(row, StudioBookingStates.Unknown);
            return false;
        }
    }

    private async Task<bool> ProviderHoldsPlaceAsync(StudioBookingRecord row, TimeZoneInfo tz, CancellationToken ct)
    {
        var startSite = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), tz);
        var day = DateOnly.FromDateTime(startSite.DateTime);

        if (row.Kind == "class")
        {
            var (visits, partial) = await _mb.ReadAllAsync<VisitWithWaitlistInfo>(async (limit, offset) =>
            {
                var r = await _mb.CallAsync((t, o, c) => _mb.Client.ClientApi.GetClientSchedule(
                    new MindbodyPublicApi.Requests.ClientApi.GetClientScheduleOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = t,
                        RequestClientId = row.MindbodyClientId,
                        RequestStartDate = QueryDate(tz, day),
                        RequestEndDate = QueryDate(tz, day, true),
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, o, c), false, ct);
                return (r.Visits, r.PaginationResponse?.TotalResults);
            });
            var hit = visits.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true);
            if (hit == null && partial) throw new StudioException(503, "unsettled");
            if (hit?.Id != null) row.VisitId = hit.Id;
            return hit != null;
        }

        var (appts, apartial) = await _mb.ReadAllAsync<Appointment>(async (limit, offset) =>
        {
            var r = await _mb.CallAsync((t, o, c) => _mb.Client.AppointmentApi.GetStaffAppointments(
                new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    RequestClientId = row.MindbodyClientId,
                    RequestStaffIds = row.StaffId == null ? null : new List<long> { row.StaffId.Value },
                    RequestStartDate = QueryDate(tz, day),
                    RequestEndDate = QueryDate(tz, day, true),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, o, c), false, ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        var wall = DateTime.SpecifyKind(startSite.DateTime, DateTimeKind.Unspecified);
        var match = appts.FirstOrDefault(a =>
            (row.AppointmentId != null ? a.Id == row.AppointmentId
                : a.PartnerExternalId == row.BookingId || (a.SessionTypeId == row.SessionTypeId && a.StartDateTime != null && Wall(a.StartDateTime) == wall))
            && !IsCancelledStatus(a.Status));
        if (match == null && apartial) throw new StudioException(503, "unsettled");
        if (match?.Id != null) row.AppointmentId = match.Id;
        return match != null;
    }

    private static bool IsCancelledStatus(MindbodyPublicApi.Models.Enums.Status? status) =>
        status != null && (status.Is("Cancelled") || status.Is("LateCancelled"));

    // ------------------------------------------------------------------ 4. cancel

    public async Task CancelClassBookingAsync(string userName, string bookingId, CancellationToken ct) =>
        await CancelAsync(userName, bookingId, "class", ct);

    public async Task CancelAppointmentBookingAsync(string userName, string bookingId, CancellationToken ct) =>
        await CancelAsync(userName, bookingId, "appointment", ct);

    private async Task CancelAsync(string userName, string bookingId, string kind, CancellationToken ct)
    {
        var tz = await _mb.GetSiteTimeZoneAsync(ct);
        var key = NormalizeUser(userName);

        for (var attempt = 0; attempt < 6; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FindAsync(new object[] { bookingId }, ct);
            // Not theirs and not there look the same.
            if (row == null || row.UserKey != key || row.Kind != kind)
                throw new StudioException(404, "There is no such booking.");

            switch (row.State)
            {
                case StudioBookingStates.Cancelled:
                    return;   // repeated cancel: already done
                case StudioBookingStates.Booked:
                    {
                        row.State = StudioBookingStates.Cancelling;
                        row.UpdatedUtc = DateTime.UtcNow;
                        try { await _db.SaveChangesAsync(ct); }
                        catch (DbUpdateConcurrencyException) { continue; }   // another cancel won: look again
                        await CancelAtProviderAsync(row, tz, ct);
                        return;
                    }
                default:
                    if (row.State == StudioBookingStates.Unknown || DateTime.UtcNow - row.UpdatedUtc > StaleClaim)
                    {
                        await SettleBookingAsync(row, tz, ct);
                        continue;
                    }
                    await Task.Delay(400, ct);
                    continue;
            }
        }
        throw new StudioException(409, "This booking is being changed; please try again in a moment.");
    }

    private async Task CancelAtProviderAsync(StudioBookingRecord row, TimeZoneInfo tz, CancellationToken ct)
    {
        try
        {
            if (row.Kind == "class")
            {
                await _mb.CallAsync((t, o, c) => _mb.Client.ClassApi.RemoveClientFromClass(new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId },
                }, o, c), write: true, ct);
            }
            else
            {
                await _mb.CallAsync((t, o, c) => _mb.Client.AppointmentApi.UpdateAppointment(new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = row.AppointmentId!.Value, Execute = "cancel" },
                }, o, c), write: true, ct, asStaff: false);
            }
            await SetBookingStateAsync(row, StudioBookingStates.Cancelled);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            if (await SettleBookingAsync(row, tz, ct) && row.State == StudioBookingStates.Cancelled)
                return;
            if (row.State == StudioBookingStates.Booked)
                throw new StudioException(503, "The cancellation could not be completed just now; please try again.", ex);
            throw new StudioException(503, "The cancellation could not be confirmed just now; please try again.", ex);
        }
        catch (StudioException ex)
        {
            // A refusal such as "already removed" is settled by looking, not reported as a failure.
            try
            {
                var held = await ProviderHoldsPlaceAsync(row, tz, ct);
                if (!held)
                {
                    await SetBookingStateAsync(row, StudioBookingStates.Cancelled);
                    return;
                }
            }
            catch (StudioException) { /* fall through and give the claim back */ }
            await SetBookingStateAsync(row, StudioBookingStates.Booked);
            throw new StudioException(ex.Status, ex.Reason, ex);
        }
    }

    // ------------------------------------------------------------------ 5. trainers

    public async Task<StudioList<StudioTrainer>> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, partial) = await _mb.ReadAllAsync<Staff>(async (limit, offset) =>
        {
            var r = await _mb.CallAsync((t, o, c) => _mb.Client.StaffApi.GetStaff(new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
            { SiteId = _mb.SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset }, o, c), false, ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var items = staff
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new StudioTrainer(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new StudioList<StudioTrainer>(items, partial);
    }

    // ------------------------------------------------------------------ results

    private static StudioBookingResult ToResult(StudioBookingRecord b, TimeZoneInfo tz)
    {
        var start = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.StartUtc, DateTimeKind.Utc)), tz);
        var end = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.EndUtc, DateTimeKind.Utc)), tz);
        return new StudioBookingResult(b.BookingId, b.Kind, Iso(start), Iso(end), b.ClassId, b.SessionTypeId, b.LocationId, b.StaffId);
    }
}
