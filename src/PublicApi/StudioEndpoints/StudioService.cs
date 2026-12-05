using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio bookings: the rules between the endpoints and the Mindbody gateway.</summary>
public class StudioService
{
    /// <summary>Total budget for one request, across every Mindbody call it makes.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private const int PageSize = 100;

    private readonly MindbodyGateway _mb;
    private readonly StudioSite _site;
    private readonly StudioClaims _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioSite site, StudioClaims claims, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger, TimeProvider? time = null)
    {
        _mb = mb;
        _site = site;
        _claims = claims;
        _users = users;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ------------------------------------------------------------------ classes

    public async Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        var tz = await _site.GetTimeZoneAsync(ct);
        var today = StudioTime.Today(tz, _time);
        var fromDay = ParseDay(from, "from") ?? today;
        var toDay = ParseDay(to, "to") ?? fromDay.AddDays(7);
        if (toDay < fromDay) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        if (toDay.DayNumber - fromDay.DayNumber > 366)
            throw new StudioException(400, "range_too_long", "The range can cover at most 366 days.");

        var (classes, total, truncated) = await FetchClassesAsync(StudioTime.StartOfDay(fromDay, tz), StudioTime.StartOfDay(toDay, tz), null, ct);
        var now = _time.GetUtcNow();
        var lastInstant = StudioTime.StartOfDay(toDay.AddDays(1), tz);
        var result = classes
            .Where(c => IsShopperVisible(c, tz, now))
            .Select(c => ToDto(c, tz))
            .Where(c => c.StartTime >= StudioTime.StartOfDay(fromDay, tz) && c.StartTime < lastInstant)
            .OrderBy(c => c.StartTime)
            .ToList();
        return new ClassListResponse(result, result.Count, truncated);
    }

    private async Task<(List<Class> Items, int? Total, bool Truncated)> FetchClassesAsync(
        DateTimeOffset start, DateTimeOffset end, int? classId, CancellationToken ct) =>
        await _mb.ReadAllPagesAsync("GetClasses",
            (token, limit, offset, c) => _mb.Sdk.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classId is int id ? new[] { id } : null,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = classId is null ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Classes, r => r.PaginationResponse, PageSize, 50, ct);

    private static bool IsFull(Class c) =>
        (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max) ||
        (c.WebCapacity is int web && web > 0 && c.WebBooked is int wb && wb >= web);

    /// <summary>The one predicate behind "classes shoppers can attend": the list and the booking use it alike.</summary>
    private static bool IsShopperVisible(Class c, TimeZoneInfo tz, DateTimeOffset now) =>
        c.Id is not null && c.StartDateTime is not null &&
        c.IsCanceled != true && c.Active == true &&
        StudioTime.FromSiteLocal(c.StartDateTime.Value, tz) > now && !IsFull(c);

    private static ClassDto ToDto(Class c, TimeZoneInfo tz)
    {
        var start = StudioTime.FromSiteLocal(c.StartDateTime!.Value, tz);
        var end = c.EndDateTime is { } e ? StudioTime.FromSiteLocal(e, tz) : start;
        int? spots = c.MaxCapacity is int m && c.TotalBooked is int b ? Math.Max(0, m - b) : null;
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name, start, end,
            c.Staff?.DisplayName ?? c.Staff?.Name, c.Location?.Id, c.Location?.Name, spots);
    }

    private async Task<Class> GetClassByIdAsync(int classId, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = StudioTime.Today(tz, _time);
        var (items, _, _) = await FetchClassesAsync(StudioTime.StartOfDay(today.AddDays(-1), tz), StudioTime.StartOfDay(today.AddDays(90), tz), classId, ct);
        return items.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, "class_not_found", $"Class {classId} is not in the studio timetable.");
    }

    // ------------------------------------------------------------------ slots

    public async Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, string? from, string? to, int pageSize, int pageIndex, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (pageSize is < 1 or > 500) throw new StudioException(400, "invalid_page_size", "pageSize must be between 1 and 500.");
        if (pageIndex < 0) throw new StudioException(400, "invalid_page_index", "pageIndex must not be negative.");
        var tz = await _site.GetTimeZoneAsync(ct);
        var today = StudioTime.Today(tz, _time);
        var fromDay = ParseDay(from, "from") ?? today;
        var toDay = ParseDay(to, "to") ?? fromDay;
        if (toDay < fromDay) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        if (toDay.DayNumber - fromDay.DayNumber > 3660)
            throw new StudioException(400, "range_too_long", "The range can cover at most 3661 days.");

        var sessionType = await _site.RequireSessionTypeAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60);

        var (raw, _, truncated) = await _mb.ReadAllPagesAsync("GetActiveSessionTimes",
            (token, limit, offset, c) => _mb.Sdk.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.ActiveSessionTimes, r => r.PaginationResponse, PageSize, 20, ct);

        // Only the time of day matters: the provider ignores the date part.
        var times = raw.Select(ParseTimeOfDay).Where(t => t is not null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var now = _time.GetUtcNow();
        // Start times of one day (nonexistent local times skipped, past times of today dropped).
        List<DateTimeOffset> DayStarts(DateOnly day)
        {
            var list = new List<DateTimeOffset>(times.Count);
            foreach (var t in times)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(t));
                if (tz.IsInvalidTime(wall)) continue;
                var start = StudioTime.FromSiteLocal(wall, tz);
                if (start > now) list.Add(start);
            }
            return list;
        }
        // Whole days are counted, not built, so a range of years stays cheap; only today and clock-change days are expanded.
        int DayCount(DateOnly day)
        {
            var dayStart = day.ToDateTime(TimeOnly.MinValue);
            var plain = day > today && tz.IsDaylightSavingTime(dayStart) == tz.IsDaylightSavingTime(dayStart.AddDays(1).AddTicks(-1))
                        && tz.GetUtcOffset(dayStart) == tz.GetUtcOffset(dayStart.AddHours(23));
            return plain ? times.Count : DayStarts(day).Count;
        }

        var totalCount = 0;
        var skip = pageIndex * pageSize;
        var page = new List<SlotDto>();
        for (var day = fromDay; day <= toDay; day = day.AddDays(1))
        {
            var count = DayCount(day);
            if (totalCount + count > skip && page.Count < pageSize)
            {
                var starts = DayStarts(day);
                foreach (var start in starts.Skip(Math.Max(0, skip - totalCount)).Take(pageSize - page.Count))
                    page.Add(new SlotDto(start, start + length));
            }
            totalCount += count;
        }
        var pageCount = (totalCount + pageSize - 1) / pageSize;
        return new SlotListResponse(sessionTypeId, page, totalCount, pageIndex, pageCount, truncated);
    }

    private static TimeSpan? ParseTimeOfDay(string s)
    {
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return dto.DateTime.TimeOfDay;
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) return ts;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return dt.TimeOfDay;
        return null;
    }

    // ------------------------------------------------------------------ studio client

    private static string? ClientIdOf(StudioClaim? claim) =>
        claim is { State: StudioClaim.StateDone } ? claim.MindbodyId : null;

    public async Task<string?> GetClientIdAsync(string owner, CancellationToken ct) =>
        ClientIdOf(await _claims.FindAsync(StudioClaims.ClientKey(owner), ct));

    private async Task<string> EmailOfAsync(string owner)
    {
        var user = await _users.FindByNameAsync(owner);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && owner.Contains('@')) email = owner;
        return string.IsNullOrWhiteSpace(email)
            ? throw new StudioException(400, "email_required", "Your account has no e-mail address to register with the studio.")
            : email!;
    }

    /// <summary>The studio client of a shopper, created once from their eShop identity at the first booking.</summary>
    private async Task<string> EnsureClientAsync(string owner, NewClientDetails? d, CancellationToken ct)
    {
        var key = StudioClaims.ClientKey(owner);
        var done = ClientIdOf(await _claims.FindAsync(key, ct));
        if (done is not null) return done;

        var email = await EmailOfAsync(owner);

        var result = await _claims.TryBeginAsync(key, StudioClaim.KindClient, owner, ct);
        if (result == ClaimResult.Existing)
        {
            // Another request is creating (or already created) this client: wait for it briefly.
            for (var i = 0; i < 20; i++)
            {
                var c = await _claims.ReloadAsync(key, ct);
                if (ClientIdOf(c) is { } id) return id;
                if (c is null || _claims.IsStalePending(c)) return await EnsureClientAsync(owner, d, ct);
                await Task.Delay(500, ct);
            }
            throw new StudioException(409, "client_in_progress", "Your studio profile is being created, try again in a moment.");
        }

        var claim = _claims.Current!;
        try
        {
            var existing = await FindClientByEmailAsync(email, ct);
            if (existing is not null)
            {
                await _claims.CompleteAsync(claim, existing, ct);
                return existing;
            }

            // Not a studio client yet: the new-client details are needed.
            var details = ValidateDetails(d);
            var locations = await _site.GetLocationsAsync(ct);
            var location = locations.FirstOrDefault(l => l.Id == details.HomeLocationId)
                ?? throw new StudioException(400, "unknown_location", $"Location {details.HomeLocationId} is not a studio location.");
            var referrals = await _site.GetReferralTypesAsync(ct);
            var referral = referrals.Count == 0 ? details.ReferredBy
                : referrals.FirstOrDefault(r => string.Equals(r, details.ReferredBy, StringComparison.OrdinalIgnoreCase))
                  ?? throw new StudioException(400, "unknown_referral", $"'{details.ReferredBy}' is not one of the studio's referral choices: {string.Join(", ", referrals)}.");
            var (first, last) = (details.FirstName!.Trim(), details.LastName!.Trim());
            AddClientResponse response;
            try
            {
                response = await _mb.WriteAsync("AddClient", (token, c) => _mb.Sdk.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientRequest
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        AddressLine1 = details.AddressLine1!.Trim(),
                        City = details.City!.Trim(),
                        State = details.State!.Trim(),
                        PostalCode = details.PostalCode!.Trim(),
                        BirthDate = new DateTimeOffset(details.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = details.MobilePhone!.Trim(),
                        ReferredBy = referral,
                        HomeLocation = new Location { Id = location.Id },
                        SendScheduleEmails = false,
                        SendAccountEmails = false,
                        SendPromotionalEmails = false,
                    },
                }, MindbodyGateway.NoRetry, c), ct);
            }
            catch (StudioOutcomeUnknownException)
            {
                // The write may have landed: settle it by looking the client up by the e-mail we sent.
                var found = await FindClientByEmailAsync(email, ct);
                if (found is null) { await _claims.ReleaseAsync(claim, ct); throw; }
                await _claims.CompleteAsync(claim, found, ct);
                return found;
            }

            var clientId = response.Client?.Id;
            if (string.IsNullOrEmpty(clientId))
            {
                clientId = await FindClientByEmailAsync(email, ct)
                    ?? throw new StudioException(502, "provider_unreadable", "The studio system did not return the new client.");
            }
            await _claims.CompleteAsync(claim, clientId, ct);
            _logger.LogInformation("Studio client created for {User}", owner);
            return clientId;
        }
        catch (StudioOutcomeUnknownException) { throw; }
        catch (StudioException)
        {
            if (claim.State == StudioClaim.StatePending) await _claims.ReleaseAsync(claim, ct);
            throw;
        }
    }

    private async Task<string?> FindClientByEmailAsync(string email, CancellationToken ct)
    {
        var (clients, _, _) = await _mb.ReadAllPagesAsync("GetClients",
            (token, limit, offset, c) => _mb.Sdk.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Clients, r => r.PaginationResponse, PageSize, 5, ct);
        return clients.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private static NewClientDetails ValidateDetails(NewClientDetails? d)
    {
        var missing = new List<string>();
        if (d is null) d = new NewClientDetails();
        if (string.IsNullOrWhiteSpace(d.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(d.LastName)) missing.Add("lastName");
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "client_details_required",
                "Your first booking needs your studio details. Missing: " + string.Join(", ", missing) + ".");
        if (d.BirthDate > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "invalid_birth_date", "birthDate cannot be in the future.");
        return d;
    }

    // ------------------------------------------------------------------ class booking

    public Task<BookingResponse> BookClassAsync(string owner, ClassBookingRequest request, CancellationToken ct) =>
        BookClassCoreAsync(owner, request.ClassId, request.Client, false, ct);

    public async Task<BookingResponse> AdminBookClassAsync(string shopper, int classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper))
            throw new StudioException(400, "shopper_required", "The shopper's user name is required.");
        var user = await _users.FindByNameAsync(shopper)
            ?? throw new StudioException(404, "shopper_not_found", $"No shopper '{shopper}'.");
        return await BookClassCoreAsync(user.UserName!, classId, null, true, ct);
    }

    private async Task<BookingResponse> BookClassCoreAsync(string owner, int classId, NewClientDetails? details, bool admin, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (classId <= 0) throw new StudioException(400, "invalid_class", "classId is required.");
        var tz = await _site.GetTimeZoneAsync(ct);

        string clientId;
        if (admin)
        {
            clientId = await GetClientIdAsync(owner, ct)
                ?? throw new StudioException(409, "shopper_not_a_studio_client",
                    "This shopper is not a studio client yet; their first booking creates it.");
        }
        else clientId = await EnsureClientAsync(owner, details, ct);

        var cls = await GetClassByIdAsync(classId, tz, ct);
        if (cls.IsCanceled == true) throw new StudioException(409, "class_cancelled", "This class has been cancelled.");
        var start = StudioTime.FromSiteLocal(cls.StartDateTime!.Value, tz);
        if (!admin)
        {
            if (cls.Active != true) throw new StudioException(404, "class_not_found", $"Class {classId} is not open to shoppers.");
            if (start <= _time.GetUtcNow()) throw new StudioException(409, "class_started", "This class has already started.");
        }
        if (IsFull(cls)) throw new StudioException(409, "class_full", "This class is full.");

        var key = StudioClaims.ClassKey(owner, classId);
        var result = await _claims.TryBeginAsync(key, StudioClaim.KindClass, owner, ct);
        if (result == ClaimResult.Existing)
        {
            var existing = await SettleExistingAsync(_claims.Existing!, ct);
            if (existing.State == StudioClaim.StateDone)
            {
                var visit = await FindClassVisitAsync(clientId, classId, start, tz, ct);
                if (visit is not null)
                    return ToBooking(existing.MindbodyId!, classId, start, EndOf(cls, tz), true);
                // The booking no longer exists at the studio (cancelled there): retire our record and book again.
                await _claims.TryTransitionAsync(existing, StudioClaim.StateDone, StudioClaim.StateCancelled, ct);
                return await BookClassCoreAsync(owner, classId, details, admin, requestCt);
            }
            throw new StudioException(409, "booking_in_progress", "This booking is being processed, try again in a moment.");
        }

        var claim = _claims.Current!;
        if (result == ClaimResult.AcquiredNeedsReconcile)
        {
            var visit = await FindClassVisitAsync(clientId, classId, start, tz, ct);
            if (visit?.Id is long vid)
            {
                await _claims.CompleteAsync(claim, vid.ToString(CultureInfo.InvariantCulture), ct);
                return ToBooking(vid.ToString(CultureInfo.InvariantCulture), classId, start, EndOf(cls, tz), true);
            }
        }

        try
        {
            var clientServiceId = await FindUsableServiceAsync(clientId, classId, null, ct);
            AddClientToClassResponse response;
            try
            {
                response = await _mb.WriteAsync("AddClientToClass", (token, c) => _mb.Sdk.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        ClientServiceId = clientServiceId,
                        Waitlist = false,
                        SendEmail = false,
                    },
                }, MindbodyGateway.NoRetry, c), ct);
            }
            catch (StudioOutcomeUnknownException)
            {
                var visit = await FindClassVisitAsync(clientId, classId, start, tz, ct);
                if (visit?.Id is long vid)
                {
                    await _claims.CompleteAsync(claim, vid.ToString(CultureInfo.InvariantCulture), ct);
                    return ToBooking(vid.ToString(CultureInfo.InvariantCulture), classId, start, EndOf(cls, tz), true);
                }
                await _claims.ReleaseAsync(claim, ct);   // proven not booked: a retry is safe
                throw;
            }

            var bookingId = response.Visit?.Id;
            if (response.Visit?.WaitlistEntryId is not null)
                throw new StudioException(409, "class_full", "This class is full.");
            if (bookingId is null)
            {
                var visit = await FindClassVisitAsync(clientId, classId, start, tz, ct);
                bookingId = visit?.Id ?? throw new StudioException(502, "provider_unreadable", "The studio system did not return the booking.");
            }
            var id = bookingId.Value.ToString(CultureInfo.InvariantCulture);
            await _claims.CompleteAsync(claim, id, ct);
            _logger.LogInformation("Class {ClassId} booked for {User}: booking {BookingId}", classId, owner, id);
            return ToBooking(id, classId, start, EndOf(cls, tz), false);
        }
        catch (StudioOutcomeUnknownException) { throw; }
        catch (StudioException)
        {
            if (claim.State == StudioClaim.StatePending) await _claims.ReleaseAsync(claim, ct);
            throw;
        }
    }

    /// <summary>A request racing the first one for the same booking waits briefly for it to finish.</summary>
    private async Task<StudioClaim> SettleExistingAsync(StudioClaim existing, CancellationToken ct)
    {
        for (var i = 0; i < 20 && existing.State == StudioClaim.StatePending && !_claims.IsStalePending(existing); i++)
        {
            await Task.Delay(500, ct);
            existing = await _claims.ReloadAsync(existing.Key, ct) ?? existing;
        }
        return existing;
    }

    private static DateTimeOffset EndOf(Class c, TimeZoneInfo tz) =>
        c.EndDateTime is { } e ? StudioTime.FromSiteLocal(e, tz) : StudioTime.FromSiteLocal(c.StartDateTime!.Value, tz);

    private static BookingResponse ToBooking(string id, int classId, DateTimeOffset start, DateTimeOffset end, bool already) =>
        new(long.Parse(id, CultureInfo.InvariantCulture), "class", classId, null, null, start, end, already);

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var (visits, _, _) = await ReadScheduleAsync(clientId, start, tz, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.WaitlistInfo?.WaitlistId is null);
    }

    private Task<(List<VisitWithWaitlistInfo> Items, int? Total, bool Truncated)> ReadScheduleAsync(
        string clientId, DateTimeOffset around, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(around, tz).DateTime);
        return _mb.ReadAllPagesAsync("GetClientSchedule",
            (token, limit, offset, c) => _mb.Sdk.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.StartOfDay(day.AddDays(-1), tz),
                RequestEndDate = StudioTime.StartOfDay(day.AddDays(1), tz),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Visits, r => r.PaginationResponse, PageSize, 5, ct);
    }

    /// <summary>An active pricing option of the client to pay with, if they have one; the studio decides otherwise.</summary>
    private async Task<int?> FindUsableServiceAsync(string clientId, int? classId, int? sessionTypeId, CancellationToken ct)
    {
        var (services, _, _) = await _mb.ReadAllPagesAsync("GetClientServices",
            (token, limit, offset, c) => _mb.Sdk.ClientApi.GetClientServices(new GetClientServicesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestClassId = classId,
                RequestSessionTypeId = sessionTypeId,
                RequestShowActiveOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.ClientServices, r => r.PaginationResponse, PageSize, 5, ct);
        var now = _time.GetUtcNow();
        var usable = services.FirstOrDefault(s => s.Id is not null && s.Current != false &&
                                                  (s.Remaining is null || s.Remaining > 0) &&
                                                  (s.ExpirationDate is null || s.ExpirationDate > now))?.Id;
        return usable is long id && id <= int.MaxValue ? (int)id : null;
    }

    // ------------------------------------------------------------------ appointment booking

    public async Task<BookingResponse> BookAppointmentAsync(string owner, AppointmentBookingRequest r, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (r.SessionTypeId <= 0 || r.StaffId <= 0 || r.LocationId <= 0 || r.StartTime == default)
            throw new StudioException(400, "invalid_request", "sessionTypeId, staffId, locationId and startTime are required.");
        var tz = await _site.GetTimeZoneAsync(ct);
        var sessionType = await _site.RequireSessionTypeAsync(r.SessionTypeId, ct);
        if (sessionType.ResourceRequired == true)
            throw new StudioException(409, "resource_required", "This session needs a room or resource that cannot be chosen through the app.");
        var start = StudioTime.InZone(r.StartTime, tz);
        if (start <= _time.GetUtcNow()) throw new StudioException(409, "slot_in_the_past", "That time has passed.");

        var clientId = await EnsureClientAsync(owner, r.Client, ct);
        var end = start + TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60);

        var key = StudioClaims.AppointmentKey(owner, r.SessionTypeId, r.StaffId, start);
        var result = await _claims.TryBeginAsync(key, StudioClaim.KindAppointment, owner, ct);
        if (result == ClaimResult.Existing)
        {
            var existing = await SettleExistingAsync(_claims.Existing!, ct);
            if (existing.State == StudioClaim.StateDone)
            {
                var visit = await FindAppointmentVisitAsync(clientId, r.StaffId, start, tz, ct);
                if (visit is not null) return ToApptBooking(existing.MindbodyId!, r, start, end, true);
                await _claims.TryTransitionAsync(existing, StudioClaim.StateDone, StudioClaim.StateCancelled, ct);
                return await BookAppointmentAsync(owner, r, requestCt);
            }
            throw new StudioException(409, "booking_in_progress", "This booking is being processed, try again in a moment.");
        }

        var claim = _claims.Current!;
        if (result == ClaimResult.AcquiredNeedsReconcile)
        {
            var visit = await FindAppointmentVisitAsync(clientId, r.StaffId, start, tz, ct);
            if (visit?.AppointmentId is int aid)
            {
                await _claims.CompleteAsync(claim, aid.ToString(CultureInfo.InvariantCulture), ct);
                return ToApptBooking(aid.ToString(CultureInfo.InvariantCulture), r, start, end, true);
            }
        }

        try
        {
            // Checked after the claim, so a retry of a booking that already succeeded is answered from the claim.
            await RequireAvailabilityAsync(r, start, tz, ct);
            AddAppointmentResponse response;
            try
            {
                response = await _mb.WriteAsync("AddAppointment", (token, c) => _mb.Sdk.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = r.LocationId,
                        SessionTypeId = r.SessionTypeId,
                        StaffId = r.StaffId,
                        // The studio reads the clock part of a body date-time as its own local time and mishandles other offsets.
                        StartDateTime = StudioTime.AsStudioClock(start),
                        SendEmail = false,
                    },
                }, MindbodyGateway.NoRetry, c), ct);
            }
            catch (StudioOutcomeUnknownException)
            {
                var visit = await FindAppointmentVisitAsync(clientId, r.StaffId, start, tz, ct);
                if (visit?.AppointmentId is int aid)
                {
                    await _claims.CompleteAsync(claim, aid.ToString(CultureInfo.InvariantCulture), ct);
                    return ToApptBooking(aid.ToString(CultureInfo.InvariantCulture), r, start, end, true);
                }
                await _claims.ReleaseAsync(claim, ct);
                throw;
            }

            var bookingId = response.Appointment?.Id;
            if (bookingId is null)
            {
                var visit = await FindAppointmentVisitAsync(clientId, r.StaffId, start, tz, ct);
                bookingId = visit?.AppointmentId ?? throw new StudioException(502, "provider_unreadable", "The studio system did not return the booking.");
            }
            var id = bookingId.Value.ToString(CultureInfo.InvariantCulture);
            await _claims.CompleteAsync(claim, id, ct);
            _logger.LogInformation("Appointment booked for {User}: booking {BookingId}", owner, id);
            return ToApptBooking(id, r, start, end, false);
        }
        catch (StudioOutcomeUnknownException) { throw; }
        catch (StudioException)
        {
            if (claim.State == StudioClaim.StatePending) await _claims.ReleaseAsync(claim, ct);
            throw;
        }
    }

    private static BookingResponse ToApptBooking(string id, AppointmentBookingRequest r, DateTimeOffset start, DateTimeOffset end, bool already) =>
        new(long.Parse(id, CultureInfo.InvariantCulture), "appointment", null, r.SessionTypeId, r.StaffId, start, end, already);

    /// <summary>The requested start must lie inside one availability of that trainer at that location.</summary>
    private async Task RequireAvailabilityAsync(AppointmentBookingRequest r, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var dayStart = StudioTime.StartOfDay(day, tz);
        var (items, _, _) = await _mb.ReadAllPagesAsync("GetBookableItems",
            (token, limit, offset, c) => _mb.Sdk.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { r.SessionTypeId },
                RequestStartDate = dayStart,
                RequestEndDate = dayStart,
                RequestStaffIds = new[] { r.StaffId },
                RequestLocationIds = new[] { r.LocationId },
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            x => x.Availabilities, x => x.PaginationResponse, PageSize, 10, ct);

        var length = TimeSpan.FromMinutes(items.Select(a => a.SessionType?.DefaultTimeLength).FirstOrDefault(m => m is not null) ?? 60);
        foreach (var a in items)
        {
            if (a.Staff?.Id != r.StaffId || a.Location?.Id != r.LocationId || a.StartDateTime is null) continue;
            var from = StudioTime.FromSiteLocal(a.StartDateTime.Value, tz);
            var lastStart = a.BookableEndDateTime is { } b ? StudioTime.FromSiteLocal(b, tz)
                : a.EndDateTime is { } e ? StudioTime.FromSiteLocal(e, tz) - length : from;
            if (start >= from && start <= lastStart) return;
        }
        throw new StudioException(409, "slot_not_bookable", "No trainer is free at that time.");
    }

    private async Task<VisitWithWaitlistInfo?> FindAppointmentVisitAsync(string clientId, long staffId, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var (visits, _, _) = await ReadScheduleAsync(clientId, start, tz, ct);
        return visits.FirstOrDefault(v => v.AppointmentId is not null && v.StaffId == staffId && v.LateCancelled != true &&
                                          v.StartDateTime is { } s && StudioTime.FromSiteLocal(s, tz) == start);
    }

    // ------------------------------------------------------------------ cancel

    public Task<CancelResponse> CancelClassBookingAsync(string owner, long bookingId, CancellationToken ct) =>
        CancelAsync(owner, bookingId, StudioClaim.KindClass, ct);

    public Task<CancelResponse> CancelAppointmentAsync(string owner, long bookingId, CancellationToken ct) =>
        CancelAsync(owner, bookingId, StudioClaim.KindAppointment, ct);

    private async Task<CancelResponse> CancelAsync(string owner, long bookingId, string kind, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        var id = bookingId.ToString(CultureInfo.InvariantCulture);
        var claim = await _claims.FindByMindbodyIdAsync(kind, id, ct);
        // A booking that is not the caller's own does not exist as far as the caller can tell.
        if (claim is null || !string.Equals(claim.Owner, owner, StringComparison.OrdinalIgnoreCase))
            throw new StudioException(404, "booking_not_found", "No such booking.");
        if (claim.State == StudioClaim.StateCancelled) return new CancelResponse(bookingId, true);
        if (claim.State == StudioClaim.StateCancelling)
            return await AwaitCancelAsync(claim.Key, bookingId, ct);
        if (claim.State != StudioClaim.StateDone)
            throw new StudioException(404, "booking_not_found", "No such booking.");

        var clientId = await GetClientIdAsync(owner, ct)
            ?? throw new StudioException(404, "booking_not_found", "No such booking.");

        // Only one caller wins this transition; the loser (a retry racing the first) never reaches Mindbody.
        if (!await _claims.TryTransitionAsync(claim, StudioClaim.StateDone, StudioClaim.StateCancelling, ct))
        {
            return await AwaitCancelAsync(claim.Key, bookingId, ct);
        }

        var tz = await _site.GetTimeZoneAsync(ct);
        try
        {
            try
            {
                if (kind == StudioClaim.KindClass)
                {
                    var classId = int.Parse(claim.Key[(claim.Key.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);
                    await _mb.WriteAsync("RemoveClientFromClass", (token, c) => _mb.Sdk.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = classId,
                            ClientId = clientId,
                            VisitId = checked((int)bookingId),
                            SendEmail = false,
                        },
                    }, MindbodyGateway.NoRetry, c), ct);
                }
                else
                {
                    await _mb.WriteAsync("UpdateAppointment", (token, c) => _mb.Sdk.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                    }, MindbodyGateway.NoRetry, c), ct);
                }
            }
            catch (StudioOutcomeUnknownException)
            {
                // Did it land? Re-read the client's schedule around the booking.
                var gone = await IsBookingGoneAsync(kind, bookingId, claim, clientId, tz, ct);
                if (!gone) { await _claims.TryTransitionAsync(claim, StudioClaim.StateCancelling, StudioClaim.StateDone, ct); throw; }
            }
        }
        catch (StudioOutcomeUnknownException) { throw; }
        catch (StudioException)
        {
            // Refused: the booking stands, so restore it.
            if (claim.State == StudioClaim.StateCancelling)
                await _claims.TryTransitionAsync(claim, StudioClaim.StateCancelling, StudioClaim.StateDone, ct);
            throw;
        }

        await _claims.TryTransitionAsync(claim, StudioClaim.StateCancelling, StudioClaim.StateCancelled, ct);
        _logger.LogInformation("{Kind} booking {BookingId} cancelled for {User}", kind, bookingId, owner);
        return new CancelResponse(bookingId, true);
    }

    /// <summary>A cancel racing the first one waits briefly for its outcome.</summary>
    private async Task<CancelResponse> AwaitCancelAsync(string key, long bookingId, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            var now = await _claims.ReloadAsync(key, ct);
            if (now?.State == StudioClaim.StateCancelled) return new CancelResponse(bookingId, true);
            if (now?.State == StudioClaim.StateDone)
                throw new StudioException(409, "cancel_failed", "The cancellation did not go through, try again.");
            await Task.Delay(500, ct);
        }
        throw new StudioException(409, "cancel_in_progress", "This cancellation is being processed, try again in a moment.");
    }

    private async Task<bool> IsBookingGoneAsync(string kind, long bookingId, StudioClaim claim, string clientId, TimeZoneInfo tz, CancellationToken ct)
    {
        var (visits, _, _) = await ReadScheduleAsync(clientId, _time.GetUtcNow(), tz, ct);
        return !visits.Any(v => v.LateCancelled != true &&
            (kind == StudioClaim.KindClass ? v.Id == bookingId : v.AppointmentId == bookingId));
    }

    // ------------------------------------------------------------------ trainers

    public async Task<TrainerListResponse> ListTrainersAsync(int pageSize, int pageIndex, bool includeInactive, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (pageSize is < 1 or > 200) throw new StudioException(400, "invalid_page_size", "pageSize must be between 1 and 200.");
        if (pageIndex < 0) throw new StudioException(400, "invalid_page_index", "pageIndex must not be negative.");
        var response = await _mb.ReadAsync("GetStaff", (token, c) => _mb.Sdk.StaffApi.GetStaff(new GetStaffOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestIncludeInactive = includeInactive,
            RequestLimit = pageSize,
            RequestOffset = pageIndex * pageSize,
        }, cancellationToken: c), ct);
        var trainers = (response.StaffMembers ?? Array.Empty<Staff>()).Select(s => new TrainerDto(
            s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active,
            s.AppointmentInstructor, s.ClassTeacher)).ToList();
        var total = response.PaginationResponse?.TotalResults ?? pageIndex * pageSize + trainers.Count;
        return new TrainerListResponse(trainers, total, (total + pageSize - 1) / pageSize, pageIndex);
    }

    // ------------------------------------------------------------------ helpers

    private static DateOnly? ParseDay(string? s, string name)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, "invalid_date", $"'{name}' must be a date such as 2026-12-31.");
    }
}
