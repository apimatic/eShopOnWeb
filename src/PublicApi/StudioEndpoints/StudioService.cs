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
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features. Every Mindbody call goes through <see cref="StudioGateway"/>.</summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private const int MaxRangeDaysClasses = 92;
    private const int MaxRangeDaysSlots = 400;
    private const int MaxSlots = 50000;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly StudioGateway _gw;
    private readonly StudioClaims _claims;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, StudioClaims claims, SiteClock clock,
        ILogger<StudioService> logger)
    {
        _gw = gw;
        _claims = claims;
        _clock = clock;
        _logger = logger;
    }

    // ------------------------------------------------------------------ identity

    /// <summary>The caller is whoever the JWT says: its name claim is the eShop identity (no directory lookup).</summary>
    public StudioUser Caller(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new StudioException(401, "The token carries no user name.", "unknown_user");
        return StudioUser.From(userName);
    }

    private static StudioUser Shopper(string? shopper)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.", "missing_shopper");
        return StudioUser.From(shopper);
    }

    // ------------------------------------------------------------------ 1. classes

    public async Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var today = DateOnly.FromDateTime(await _clock.LocalNowAsync(ct));
        var fromDate = from == null ? today : SiteClock.ParseDate(from, zone, "from");
        var toDate = to == null ? (from == null ? today.AddDays(7) : fromDate.AddDays(7)) : SiteClock.ParseDate(to, zone, "to");
        if (toDate < fromDate) throw new StudioException(400, "'to' must not be before 'from'.", "invalid_range");
        if (toDate.DayNumber - fromDate.DayNumber > MaxRangeDaysClasses)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDaysClasses} days.", "range_too_large");

        var nowLocal = await _clock.LocalNowAsync(ct);
        var result = new List<Class>();
        var total = 0;
        var offset = 0;
        var pages = 0;
        while (true)
        {
            var page = await _gw.ReadAsync(t => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestStartDateTime = SiteClock.Query(fromDate),
                RequestEndDateTime = SiteClock.Query(toDate, 23, 59, 59),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = page.Classes ?? [];
            total = page.PaginationResponse?.TotalResults ?? (offset + items.Count);
            result.AddRange(items);
            offset += items.Count;
            pages++;
            if (items.Count == 0 || offset >= total) break;
            if (pages >= MaxPages) break;
        }

        var truncated = offset < total;
        var attendable = result.Where(c => Attendable(c, nowLocal))
            .Where(c => c.StartDateTime.HasValue)
            .Where(c => { var d = DateOnly.FromDateTime(c.StartDateTime!.Value.DateTime); return d >= fromDate && d <= toDate; })
            .OrderBy(c => c.StartDateTime!.Value.DateTime).ThenBy(c => c.Id)
            .Select(c => ToDto(c, zone)).ToList();

        string? nextFrom = null;
        if (truncated)
        {
            var last = result.Where(c => c.StartDateTime.HasValue).Select(c => c.StartDateTime!.Value.DateTime).DefaultIfEmpty().Max();
            nextFrom = DateOnly.FromDateTime(last).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return new ClassListResponse(fromDate.ToString("yyyy-MM-dd"), toDate.ToString("yyyy-MM-dd"), attendable, truncated, total, nextFrom);
    }

    /// <summary>The one predicate for "a shopper can attend this class": the list and the booking both use it.</summary>
    private static bool Attendable(Class c, DateTime nowLocal)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (c.SemesterId != null) return false; // a course/semester class cannot be booked as a single drop-in place
        if (c.EndDateTime is null || c.StartDateTime is null) return false;
        if (c.EndDateTime.Value.DateTime <= nowLocal) return false;
        if (c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max) return false;
        if (c.WebCapacity is { } wc && c.WebBooked is { } wb && wb >= wc) return false;
        return true;
    }

    private static ClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id ?? 0, c.ClassDescription?.Name, c.ClassDescription?.Description,
        SiteClock.Iso(c.StartDateTime!.Value.DateTime, zone), SiteClock.Iso(c.EndDateTime!.Value.DateTime, zone),
        c.Location?.Id, c.Location?.Name, c.Staff?.Id, c.Staff?.DisplayName ?? c.Staff?.Name,
        c.MaxCapacity is { } m && c.TotalBooked is { } b ? Math.Max(0, m - b) : null);

    private async Task<Class> FetchClassAsync(int classId, bool shopperView, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(await _clock.LocalNowAsync(ct));
        var page = await _gw.ReadAsync(t => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = t,
            RequestClassIds = [classId],
            // ClassIds alone only searches today; widen the window to cover the whole timetable.
            RequestStartDateTime = SiteClock.Query(today.AddDays(-1)),
            RequestEndDateTime = SiteClock.Query(today.AddDays(730)),
            RequestHideCanceledClasses = shopperView ? true : null,
            RequestSchedulingWindow = shopperView ? true : null,
        }, cancellationToken: ct), ct);
        var c = page.Classes?.FirstOrDefault(x => x.Id == classId);
        if (c == null)
            throw new StudioException(404, shopperView ? "That class is not open for booking." : "That class is not in the timetable.", "class_not_found");
        return c;
    }

    // ------------------------------------------------------------------ 2. session times

    public async Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        if (sessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.", "missing_session_type");
        if (from == null || to == null) throw new StudioException(400, "'from' and 'to' are required.", "missing_range");
        var fromDate = SiteClock.ParseDate(from, zone, "from");
        var toDate = SiteClock.ParseDate(to, zone, "to");
        if (toDate < fromDate) throw new StudioException(400, "'to' must not be before 'from'.", "invalid_range");
        if (toDate.DayNumber - fromDate.DayNumber > MaxRangeDaysSlots)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDaysSlots} days.", "range_too_large");

        var type = await SessionTypeAsync(sessionTypeId, ct);
        var length = SessionLength(type);
        var starts = await StartGridAsync(sessionTypeId, ct);

        var nowLocal = await _clock.LocalNowAsync(ct);
        var slots = new List<SlotDto>();
        string? nextFrom = null;
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            if (slots.Count + starts.Count > MaxSlots) { nextFrom = day.ToString("yyyy-MM-dd"); break; }
            foreach (var time in starts)
            {
                var wall = day.ToDateTime(time);
                if (zone.IsInvalidTime(wall)) continue;   // does not exist on a daylight-saving gap day
                if (wall <= nowLocal) continue;           // already started
                slots.Add(new SlotDto(SiteClock.Iso(wall, zone), SiteClock.Iso(wall.AddMinutes(length), zone)));
            }
        }
        return new SlotListResponse(sessionTypeId, fromDate.ToString("yyyy-MM-dd"), toDate.ToString("yyyy-MM-dd"),
            slots, nextFrom != null, nextFrom);
    }

    private static int SessionLength(SessionType t) => t.DefaultTimeLength is > 0 ? t.DefaultTimeLength.Value
        : t.StaffTimeLength is > 0 ? t.StaffTimeLength.Value : 60;

    private async Task<SessionType> SessionTypeAsync(int id, CancellationToken ct)
    {
        var all = await _gw.CachedAsync("session-types", ReferenceTtl, async () =>
        {
            var list = new List<SessionType>();
            await foreach (var p in PagesAsync(async offset =>
            {
                var r = await _gw.ReadAsync(t => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return (r.SessionTypes ?? [], r.PaginationResponse?.TotalResults);
            })) list.Add(p);
            return list;
        });
        var type = all.FirstOrDefault(s => s.Id == id)
                   ?? throw new StudioException(404, "The studio has no session type with that id.", "session_type_not_found");
        if (type.Type != null && type.Type != Type1.Appointment)
            throw new StudioException(404, "That is not a one-to-one session type.", "session_type_not_found");
        return type;
    }

    /// <summary>The times of day a session can start (the studio's start grid; not trainer availability).</summary>
    private async Task<IReadOnlyList<TimeOnly>> StartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gw.ReadAsync(t => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = t, RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: ct), ct);
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes ?? [];
        var times = new List<TimeOnly>();
        foreach (var s in raw)
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw new StudioException(502, "The studio returned a session time that could not be read.", "studio_bad_response");
            times.Add(t);
        }
        return times.Distinct().OrderBy(x => x).ToList();
    }

    // ------------------------------------------------------------------ claims helper

    /// <summary>
    /// claim → work → record the result on the claim. A second caller waits for the first and gets its result;
    /// a refused write releases the claim; an unknown outcome leaves it Pending so the lease takeover re-reads it.
    /// </summary>
    private async Task<T> OnceAsync<T>(string key, string owner, Func<bool, Task<T>> work, Func<T, string?> idOf, CancellationToken ct)
    {
        while (true)
        {
            var outcome = await _claims.TryClaimAsync(key, owner, ct);
            if (outcome != ClaimOutcome.Lost)
            {
                T result;
                try { result = await work(outcome == ClaimOutcome.TookOver); }
                catch (UnknownOutcomeException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch { await _claims.ReleaseAsync(key); throw; }
                await _claims.SettleAsync(key, idOf(result), result!, ct);
                return result;
            }
            var row = await _claims.AwaitSettledAsync(key, ct);
            if (row?.ResultJson != null)
                return JsonSerializer.Deserialize<T>(row.ResultJson)!;
        }
    }

    // ------------------------------------------------------------------ 3c. studio client

    private static string NewIdFor(string userId)
        => "es" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId)))[..14].ToLowerInvariant();

    private async Task<string?> ExistingClientIdAsync(string userId, CancellationToken ct)
    {
        var row = await _claims.GetAsync("client:" + userId, ct);
        if (row is { Status: "Settled" }) return row.ResultId;
        // No claim (store lost, or another instance made the client): a client under this identity's own
        // deterministic id is still this shopper's. Never matched by email.
        return await FindClientAsync(NewIdFor(userId), ct);
    }

    private async Task<string> EnsureClientAsync(StudioUser user, FirstBookingDetails? details, CancellationToken ct)
    {
        var existing = await ExistingClientIdAsync(user.Id, ct);
        if (existing != null) return existing;

        var checkedDetails = await ValidateFirstBookingAsync(user, details, ct);
        var result = await OnceAsync("client:" + user.Id, user.Id,
            takeover => CreateClientAsync(user, checkedDetails, takeover, ct), c => c.ClientId, ct);
        return result.ClientId;
    }

    private async Task<FirstBookingDetails> ValidateFirstBookingAsync(StudioUser user, FirstBookingDetails? d, CancellationToken ct)
    {
        if (d == null)
            throw new StudioException(400, "This is your first booking: 'firstBooking' with homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referredBy is required.", "first_booking_required");
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "firstBooking is missing: " + string.Join(", ", missing) + ".", "first_booking_incomplete");
        if (!DateOnly.TryParseExact(d.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth) || birth > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "birthDate must be a past date in the form yyyy-MM-dd.", "invalid_birth_date");

        var locations = await LocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.", "invalid_location");
        var referrals = await ReferralTypesAsync(ct);
        if (!referrals.Contains(d.ReferredBy!, StringComparer.OrdinalIgnoreCase))
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".", "invalid_referral");

        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation",
        };
        var required = await _gw.CachedAsync("required-client-fields", ReferenceTtl, async () =>
        {
            var r = await _gw.ReadAsync(t => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
            { SiteId = _gw.SiteId, Authorization = t }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
        });
        var unmet = required.Where(f => !held.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio requires client details this app does not collect: " + string.Join(", ", unmet) + ".", "unsupported_required_field");
        return d;
    }

    private async Task<IReadOnlyList<Location>> LocationsAsync(CancellationToken ct)
        => await _gw.CachedAsync("locations", ReferenceTtl, async () =>
        {
            var list = new List<Location>();
            await foreach (var l in PagesAsync(async offset =>
            {
                var r = await _gw.ReadAsync(t => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                { SiteId = _gw.SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset }, cancellationToken: ct), ct);
                return (r.Locations ?? [], r.PaginationResponse?.TotalResults);
            })) list.Add(l);
            return (IReadOnlyList<Location>)list;
        });

    private async Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct)
        => await _gw.CachedAsync("referral-types", ReferenceTtl, async () =>
        {
            var r = await _gw.ReadAsync(t => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            { SiteId = _gw.SiteId, Authorization = t }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
        });

    private async Task<ClientRef> CreateClientAsync(StudioUser user, FirstBookingDetails d, bool takeover, CancellationToken ct)
    {
        var newId = NewIdFor(user.Id);
        if (takeover && await FindClientAsync(newId, ct) is { } found) return new ClientRef(found);

        var email = user.Email;
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var body = new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? (local.Length > 0 ? local : "Shopper") : d.FirstName!,
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName!,
            NewId = newId,
            Email = email,
            AddressLine1 = d.AddressLine1,
            City = d.City,
            State = d.State,
            PostalCode = d.PostalCode,
            BirthDate = new DateTimeOffset(DateOnly.ParseExact(d.BirthDate!, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone,
            ReferredBy = d.ReferredBy,
            HomeLocation = new Location { Id = d.HomeLocationId },
            SendScheduleEmails = false,
            SendAccountEmails = false,
            SendPromotionalEmails = false,
        };

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var r = await _gw.CallAsync(t => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                { SiteId = _gw.SiteId, Authorization = t, Body = body }, cancellationToken: ct), ct, retryOnForbidden: false);
                var id = r.Client?.Id;
                if (string.IsNullOrEmpty(id))
                    throw new StudioException(502, "The studio did not create the client record.", "studio_bad_response");
                return new ClientRef(id);
            }
            catch (StudioException ex) when (ex.StatusCode is 422 or 409 or 400)
            {
                // The create may have lost a race (same NewId already exists): that client is the one we want.
                if (await FindClientAsync(newId, ct) is { } winner) return new ClientRef(winner);
                if (ex.Reason.Contains("already", StringComparison.OrdinalIgnoreCase) || ex.Reason.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
                    throw new StudioException(409, "The studio already has a client with these details; ask the front desk to link the account.", "client_exists", ex);
                throw;
            }
            catch (SdkConnectionException)
            {
                // The write may have landed: look it up by the id we sent before deciding anything.
                if (await FindClientForOutcomeAsync(newId, ct) is { } landed) return new ClientRef(landed);
            }
        }
        throw new UnknownOutcomeException("The studio did not confirm the client record; repeat the request shortly.");
    }

    private async Task<string?> FindClientAsync(string newId, CancellationToken ct)
    {
        var r = await _gw.ReadAsync(t => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        { SiteId = _gw.SiteId, Authorization = t, RequestClientIDs = [newId], RequestIncludeInactive = true }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string?> FindClientForOutcomeAsync(string newId, CancellationToken ct)
    {
        try { return await FindClientAsync(newId, ct); }
        catch (StudioException ex) { throw new UnknownOutcomeException("The studio did not confirm the client record; repeat the request shortly.", ex); }
    }

    // ------------------------------------------------------------------ 3a. book a class (shopper and admin)

    public async Task<ClassBookingResponse> BookClassAsync(StudioUser user, ClassBookingRequest request, bool asAdmin, CancellationToken ct)
    {
        if (request.ClassId <= 0) throw new StudioException(400, "'classId' is required.", "missing_class");
        var clientId = await EnsureClientAsync(user, request.FirstBooking, ct);
        var zone = await _clock.ZoneAsync(ct);
        var key = $"class-booking:{user.Id}:{request.ClassId}";
        return await OnceAsync(key, user.Id, async takeover =>
        {
            var cls = await FetchClassAsync(request.ClassId, shopperView: !asAdmin, ct);
            if (takeover && await FindVisitAsync(clientId, cls, ct) is { } landed) return Booked(landed, request.ClassId, zone);

            if (!asAdmin)
            {
                if (!Attendable(cls, await _clock.LocalNowAsync(ct)))
                    throw new StudioException(409, "That class cannot be booked: it is full, over or not open for booking.", "class_unavailable");
            }
            else
            {
                if (cls.IsCanceled == true) throw new StudioException(409, "That class is cancelled.", "class_cancelled");
                if (cls.MaxCapacity is { } max && cls.TotalBooked is { } booked && booked >= max)
                    throw new StudioException(409, "That class is full.", "class_full");
            }

            var visit = await AddToClassAsync(clientId, cls, ct);
            return Booked(visit, request.ClassId, zone);
        }, b => b.BookingId.ToString(CultureInfo.InvariantCulture), ct);
    }

    private static ClassBookingResponse Booked(VisitRef v, int classId, TimeZoneInfo zone)
        => new(v.Id, classId, SiteClock.Iso(v.Start, zone), SiteClock.Iso(v.End, zone));

    private record VisitRef(long Id, DateTime Start, DateTime End);

    private async Task<VisitRef> AddToClassAsync(string clientId, Class cls, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var r = await _gw.CallAsync(t => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = cls.Id!.Value },
                }, cancellationToken: ct), ct, retryOnForbidden: false);
                var v = r.Visit;
                if (v?.Id is not { } id)
                    throw new StudioException(502, "The studio did not confirm the booking.", "studio_bad_response");
                if (v.WaitlistEntryId != null && v.StartDateTime == null)
                    throw new StudioException(409, "That class is full; you were not given a place.", "class_full");
                return new VisitRef(id, (v.StartDateTime ?? cls.StartDateTime)!.Value.DateTime, (v.EndDateTime ?? cls.EndDateTime)!.Value.DateTime);
            }
            catch (SdkConnectionException)
            {
                // The booking may have landed: look the client's visits up before sending again.
                if (await FindVisitForOutcomeAsync(clientId, cls, ct) is { } landed) return landed;
            }
        }
        throw new UnknownOutcomeException("The studio did not confirm the booking; repeat the request shortly.");
    }

    private async Task<VisitRef?> FindVisitForOutcomeAsync(string clientId, Class cls, CancellationToken ct)
    {
        try { return await FindVisitAsync(clientId, cls, ct); }
        catch (StudioException ex) { throw new UnknownOutcomeException("The studio did not confirm the booking; repeat the request shortly.", ex); }
    }

    private async Task<VisitRef?> FindVisitAsync(string clientId, Class cls, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(cls.StartDateTime!.Value.DateTime);
        var visits = await VisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        var v = visits.FirstOrDefault(x => x.ClassId == cls.Id && x.Id != null && !IsCancelled(x));
        return v == null ? null : new VisitRef(v.Id!.Value, (v.StartDateTime ?? cls.StartDateTime)!.Value.DateTime, (v.EndDateTime ?? cls.EndDateTime)!.Value.DateTime);
    }

    private static bool IsCancelled(Visit v) => v.LateCancelled == true
        || v.AppointmentStatus == AppointmentStatus.Cancelled || v.AppointmentStatus == AppointmentStatus.LateCancelled;

    private async Task<List<Visit>> VisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var all = new List<Visit>();
        var offset = 0;
        for (var page = 0; page < 5; page++)
        {
            var r = await _gw.ReadAsync(t => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = t, RequestClientId = clientId,
                RequestStartDate = SiteClock.Query(from), RequestEndDate = SiteClock.Query(to, 23, 59, 59),
                RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.Visits ?? [];
            all.AddRange(items);
            offset += items.Count;
            if (items.Count < PageSize) break;
        }
        return all;
    }

    // ------------------------------------------------------------------ 3b. book an appointment

    public async Task<AppointmentBookingResponse> BookAppointmentAsync(StudioUser user, AppointmentBookingRequest request, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        if (request.SessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.", "missing_session_type");
        if (request.LocationId <= 0) throw new StudioException(400, "'locationId' is required.", "missing_location");
        if (string.IsNullOrWhiteSpace(request.StartTime) || !HasOffset.IsMatch(request.StartTime.Trim())
            || !DateTimeOffset.TryParse(request.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var startInstant))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with a UTC offset.", "invalid_start_time");
        var wall = TimeZoneInfo.ConvertTime(startInstant, zone).DateTime;
        var startKey = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), zone).ToString("yyyyMMddTHHmmZ", CultureInfo.InvariantCulture);

        var clientId = await EnsureClientAsync(user, request.FirstBooking, ct);
        var key = $"appt-booking:{user.Id}:{request.SessionTypeId}:{request.LocationId}:{startKey}";
        return await OnceAsync(key, user.Id, async takeover =>
        {
            var type = await SessionTypeAsync(request.SessionTypeId, ct);
            if (takeover && await FindAppointmentAsync(clientId, request.SessionTypeId, wall, zone, ct) is { } landed)
                return BookedAppointment(landed, zone);

            if (!(await LocationsAsync(ct)).Any(l => l.Id == request.LocationId))
                throw new StudioException(400, "'locationId' is not one of the studio's locations.", "invalid_location");
            if (wall <= await _clock.LocalNowAsync(ct))
                throw new StudioException(400, "That time has already started.", "slot_in_past");
            var grid = await StartGridAsync(request.SessionTypeId, ct);
            if (!grid.Contains(TimeOnly.FromDateTime(wall)))
                throw new StudioException(409, "That is not a time a session of this type can start.", "slot_not_offered");

            var staffId = await FindAvailableStaffAsync(request, wall, zone, ct);
            var end = wall.AddMinutes(SessionLength(type));
            var appt = await AddAppointmentAsync(clientId, request, staffId, wall, end, zone, ct);
            return BookedAppointment(appt, zone);
        }, b => b.BookingId.ToString(CultureInfo.InvariantCulture), ct);
    }

    private record ApptRef(long Id, int SessionTypeId, int LocationId, long? StaffId, DateTime Start, DateTime End);

    private static AppointmentBookingResponse BookedAppointment(ApptRef a, TimeZoneInfo zone)
        => new(a.Id, a.SessionTypeId, a.LocationId, a.StaffId, SiteClock.Iso(a.Start, zone), SiteClock.Iso(a.End, zone));

    private async Task<long> FindAvailableStaffAsync(AppointmentBookingRequest request, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var r = await _gw.ReadAsync(t => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = t,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestLocationIds = [request.LocationId],
                RequestStaffIds = request.StaffId is { } s ? [s] : null,
                RequestStartDate = SiteClock.Query(day),
                RequestEndDate = SiteClock.Query(day, 23, 59, 59),
                RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.Availabilities ?? [];
            foreach (var a in items)
            {
                if (a.StartDateTime is not { } s0 || a.Staff?.Id is not { } staff) continue;
                // Availabilities come back with an offset, so the SDK holds real instants: read them in the site zone.
                var begin = TimeZoneInfo.ConvertTime(s0, zone).DateTime;
                var last = TimeZoneInfo.ConvertTime((a.BookableEndDateTime ?? a.EndDateTime) ?? s0, zone).DateTime;
                if (a.Location?.Id is { } loc && loc != request.LocationId) continue;
                if (request.StaffId is { } want && want != staff) continue;
                if (begin <= wall && wall <= last) return staff;
            }
            offset += items.Count;
            if (items.Count < PageSize) break;
        }
        throw new StudioException(409, "No trainer is free to start a session of this type then.", "slot_unavailable");
    }

    private async Task<ApptRef> AddAppointmentAsync(string clientId, AppointmentBookingRequest request, long staffId, DateTime wall, DateTime end, TimeZoneInfo zone, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = request.LocationId,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = staffId,
                        // Mindbody reads the wall clock of a sent time and ignores its offset (verified in the sandbox: a true
                        // instant was booked at the UTC wall clock), so send the site-local wall clock as written.
                        StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                        EndDateTime = new DateTimeOffset(end, TimeSpan.Zero),
                    },
                }, cancellationToken: ct), ct, retryOnForbidden: false);
                var a = r.Appointment;
                if (a?.Id is not { } id)
                    throw new StudioException(502, "The studio did not confirm the booking.", "studio_bad_response");
                // The booking is for the slot that was asked for; its times are the validated site-local wall clock.
                return new ApptRef(id, request.SessionTypeId, request.LocationId, a.StaffId ?? staffId, wall, end);
            }
            catch (SdkConnectionException)
            {
                if (await FindAppointmentForOutcomeAsync(clientId, request.SessionTypeId, wall, zone, ct) is { } landed) return landed;
            }
        }
        throw new UnknownOutcomeException("The studio did not confirm the booking; repeat the request shortly.");
    }

    private async Task<ApptRef?> FindAppointmentForOutcomeAsync(string clientId, int sessionTypeId, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        try { return await FindAppointmentAsync(clientId, sessionTypeId, wall, zone, ct); }
        catch (StudioException ex) { throw new UnknownOutcomeException("The studio did not confirm the booking; repeat the request shortly.", ex); }
    }

    private async Task<ApptRef?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var r = await _gw.ReadAsync(t => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = t, RequestClientId = clientId,
            RequestStartDate = SiteClock.Query(day), RequestEndDate = SiteClock.Query(day, 23, 59, 59),
            RequestLimit = PageSize,
        }, cancellationToken: ct), ct);
        var a = r.Appointments?.FirstOrDefault(x => x.ClientId == clientId && x.SessionTypeId == sessionTypeId
            && x.StartDateTime is { } xs && xs.DateTime == wall && x.Id != null && !AppointmentCancelled(x));
        return a == null ? null : new ApptRef(a.Id!.Value, sessionTypeId, a.LocationId ?? 0, a.StaffId, wall, (a.EndDateTime ?? a.StartDateTime)!.Value.DateTime);
    }

    private static bool AppointmentCancelled(Appointment a)
        => a.Status == Status.Cancelled || a.Status == Status.LateCancelled;

    // ------------------------------------------------------------------ 4. cancel

    public async Task<CancelResponse> CancelClassBookingAsync(StudioUser user, long bookingId, CancellationToken ct)
    {
        // A repeat of a cancel that already went through is answered with the same success.
        var prior = await _claims.GetAsync($"cancel:class:{bookingId}", ct);
        if (prior is { Status: "Settled", ResultJson: not null } && prior.OwnerUserId == user.Id)
            return JsonSerializer.Deserialize<CancelResponse>(prior.ResultJson)!;
        var bookingKey = await OwnedClassBookingAsync(user, bookingId, ct);
        var clientId = await ExistingClientIdAsync(user.Id, ct) ?? throw NotFoundBooking();
        var result = await OnceAsync($"cancel:class:{bookingId}", user.Id, async takeover =>
        {
            if (takeover && await VisitGoneAsync(clientId, bookingId, bookingKey.ClassId, bookingKey.Day, ct))
                return new CancelResponse(bookingId, "cancelled");
            try
            {
                await _gw.CallAsync(t => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = bookingKey.ClassId, VisitId = checked((int)bookingId) },
                }, cancellationToken: ct), ct, retryOnForbidden: false);
            }
            catch (StudioException)
            {
                // Refused because it is already cancelled? That is where the shopper wanted to end up.
                if (!await VisitGoneAsync(clientId, bookingId, bookingKey.ClassId, bookingKey.Day, ct)) throw;
            }
            catch (SdkConnectionException ex)
            {
                var gone = false;
                try { gone = await VisitGoneAsync(clientId, bookingId, bookingKey.ClassId, bookingKey.Day, ct); }
                catch (StudioException) { }
                if (!gone) throw new UnknownOutcomeException("The studio did not confirm the cancellation; repeat the request shortly.", ex);
            }
            return new CancelResponse(bookingId, "cancelled");
        }, _ => bookingId.ToString(CultureInfo.InvariantCulture), ct);
        // The place is free again: let the shopper book that class once more.
        if (bookingKey.ClaimKey != null) await _claims.ReleaseAsync(bookingKey.ClaimKey);
        return result;
    }

    private static StudioException NotFoundBooking() => new(404, "No booking with that id was found for your account.", "booking_not_found");

    private record OwnedClass(string? ClaimKey, int ClassId, DateOnly Day, Visit? Visit);

    private async Task<OwnedClass> OwnedClassBookingAsync(StudioUser user, long bookingId, CancellationToken ct)
    {
        if (bookingId is <= 0 or > int.MaxValue) throw NotFoundBooking();
        var id = bookingId.ToString(CultureInfo.InvariantCulture);
        var claim = await _claims.FindBookingAsync(user.Id, "class-booking", id, ct);
        if (claim != null)
        {
            var parts = claim.Key.Split(':');
            var json = JsonSerializer.Deserialize<ClassBookingResponse>(claim.ResultJson!)!;
            var day = DateOnly.FromDateTime(DateTimeOffset.Parse(json.StartTime, CultureInfo.InvariantCulture).DateTime);
            return new OwnedClass(claim.Key, int.Parse(parts[^1], CultureInfo.InvariantCulture), day, null);
        }
        var clientId = await ExistingClientIdAsync(user.Id, ct) ?? throw NotFoundBooking();
        var today = DateOnly.FromDateTime(await _clock.LocalNowAsync(ct));
        var visits = await VisitsAsync(clientId, today.AddDays(-1), today.AddDays(366), ct);
        var v = visits.FirstOrDefault(x => x.Id == bookingId && x.ClientId == clientId && x.ClassId != null)
                ?? throw NotFoundBooking();
        return new OwnedClass(null, v.ClassId!.Value, DateOnly.FromDateTime((v.StartDateTime ?? DateTimeOffset.UtcNow).DateTime), v);
    }

    private async Task<bool> VisitGoneAsync(string clientId, long bookingId, int classId, DateOnly day, CancellationToken ct)
    {
        var visits = await VisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        var v = visits.FirstOrDefault(x => x.Id == bookingId);
        return v == null || IsCancelled(v);
    }

    public async Task<CancelResponse> CancelAppointmentBookingAsync(StudioUser user, long bookingId, CancellationToken ct)
    {
        if (bookingId is <= 0 or > int.MaxValue) throw NotFoundBooking();
        var id = bookingId.ToString(CultureInfo.InvariantCulture);
        var claim = await _claims.FindBookingAsync(user.Id, "appt-booking", id, ct);
        var clientId = await ExistingClientIdAsync(user.Id, ct);
        var repeat = await _claims.GetAsync($"cancel:appt:{bookingId}", ct);
        var repeatOwn = repeat is { Status: "Settled" } && repeat.OwnerUserId == user.Id;
        if (claim == null && !repeatOwn)
        {
            if (clientId == null) throw NotFoundBooking();
            var found = await GetAppointmentAsync(bookingId, clientId, ct);
            if (found == null || found.ClientId != clientId) throw NotFoundBooking();
        }
        if (clientId == null) throw NotFoundBooking();

        var result = await OnceAsync($"cancel:appt:{bookingId}", user.Id, async takeover =>
        {
            if (takeover && await AppointmentGoneAsync(bookingId, clientId, ct)) return new CancelResponse(bookingId, "cancelled");
            try
            {
                await _gw.CallAsync(t => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: ct), ct, retryOnForbidden: false);
            }
            catch (StudioException)
            {
                // Refused because it is already cancelled? Same outcome.
                if (!await AppointmentGoneAsync(bookingId, clientId, ct)) throw;
            }
            catch (SdkConnectionException ex)
            {
                var gone = false;
                try { gone = await AppointmentGoneAsync(bookingId, clientId, ct); }
                catch (StudioException) { }
                if (!gone) throw new UnknownOutcomeException("The studio did not confirm the cancellation; repeat the request shortly.", ex);
            }
            return new CancelResponse(bookingId, "cancelled");
        }, _ => id, ct);
        if (claim != null) await _claims.ReleaseAsync(claim.Key);
        return result;
    }

    private async Task<Appointment?> GetAppointmentAsync(long bookingId, string clientId, CancellationToken ct)
    {
        // Without dates the API only looks at today; look from yesterday to a year ahead.
        var today = DateOnly.FromDateTime(await _clock.LocalNowAsync(ct));
        var r = await _gw.ReadAsync(t => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = t, RequestAppointmentIds = [(int)bookingId], RequestClientId = clientId,
            RequestStartDate = SiteClock.Query(today.AddDays(-1)), RequestEndDate = SiteClock.Query(today.AddDays(366), 23, 59, 59),
        }, cancellationToken: ct), ct);
        return r.Appointments?.FirstOrDefault(a => a.Id == bookingId);
    }

    private async Task<bool> AppointmentGoneAsync(long bookingId, string clientId, CancellationToken ct)
    {
        var a = await GetAppointmentAsync(bookingId, clientId, ct);
        return a == null || AppointmentCancelled(a);
    }

    // ------------------------------------------------------------------ 5. trainers

    public async Task<TrainerListResponse> TrainersAsync(CancellationToken ct)
    {
        var all = new List<Staff>();
        var offset = 0;
        int? total = null;
        for (var page = 0; page < 20; page++)
        {
            var r = await _gw.ReadAsync(t => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = t, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.StaffMembers ?? [];
            total = r.PaginationResponse?.TotalResults ?? total;
            all.AddRange(items);
            offset += items.Count;
            if (items.Count == 0 || (total != null && offset >= total)) break;
        }
        var truncated = total != null && offset < total;
        var trainers = all.Where(s => s.ClassTeacher != false || s.AppointmentInstructor != false)
            .OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Id)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
        return new TrainerListResponse(trainers, truncated, total);
    }

    // ------------------------------------------------------------------ 6. admin booking

    public async Task<ClassBookingResponse> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        var shopper = Shopper(request.Shopper);
        return await BookClassAsync(shopper, new ClassBookingRequest { ClassId = request.ClassId, FirstBooking = request.FirstBooking }, asAdmin: true, ct);
    }

    // ------------------------------------------------------------------ paging

    private static async IAsyncEnumerable<T> PagesAsync<T>(Func<int, Task<(IReadOnlyList<T> Items, int? Total)>> fetch)
    {
        var offset = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw new StudioException(502, "A studio list is too large to read completely.", "studio_list_too_large");
            var (items, total) = await fetch(offset);
            foreach (var i in items) yield return i;
            offset += items.Count;
            if (items.Count == 0 || (total != null ? offset >= total : items.Count < PageSize)) yield break;
        }
    }
}
