using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Mb = MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features: class and session lists, bookings, cancellations and the staff views.</summary>
public class StudioService
{
    private const int MaxClassRangeDays = 92;
    private const int MaxSlotRangeDays = 366;
    private const int MaxPages = 20;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _logger = logger;
    }

    // Mindbody compares only the date part of a date-time filter and the SDK sends it as UTC:
    // noon UTC keeps the intended calendar date whatever the zone.
    private static DateTimeOffset Day(DateOnly d) => new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);

    private static string BaseKey(string clientId) => clientId;

    private static string Partner(string key) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32];

    // ---------------------------------------------------------------- 1. classes

    public async Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken requestAborted)
    {
        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var site = await _mb.GetSiteAsync(ct);
        var (start, end) = ParseRange(from, to, site);

        var (classes, complete) = await ReadClassesAsync(site, start, end, shopperView: true, null, ct);
        var now = _mb.Clock.GetUtcNow();
        var dtos = new List<ClassDto>();
        foreach (var c in classes)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null)
            {
                continue;
            }

            var s = site.FromWall(c.StartDateTime.Value);
            var e = site.FromWall(c.EndDateTime.Value);
            var localDate = DateOnly.FromDateTime(s.DateTime);
            if (localDate < start || localDate > end || !IsAttendable(c, s, now))
            {
                continue;
            }

            var spots = c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : (int?)null;
            dtos.Add(new ClassDto(c.Id.Value, c.ClassDescription?.Name ?? "Class", s, e,
                c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name, spots));
        }

        dtos.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return new ClassListResponse(start, end, dtos, complete);
    }

    private static bool IsAttendable(Mb.Class c, DateTimeOffset start, DateTimeOffset now) =>
        c.Active == true && c.IsCanceled != true && start > now && !IsFull(c);

    private static bool IsFull(Mb.Class c) => c.MaxCapacity.HasValue && (c.TotalBooked ?? 0) >= c.MaxCapacity.Value;

    private (DateOnly From, DateOnly To) ParseRange(string? from, string? to, SiteInfo site)
    {
        var today = site.Today(_mb.Clock);
        var start = ParseDate(from, "from") ?? today;
        var end = ParseDate(to, "to") ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (to is null && from is not null)
        {
            end = start.AddDays(7);
        }

        if (end < start)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }

        if (end.DayNumber - start.DayNumber + 1 > MaxClassRangeDays)
        {
            throw StudioException.BadRequest($"The range may cover at most {MaxClassRangeDays} days.");
        }

        return (start, end);
    }

    private static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return d;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            return DateOnly.FromDateTime(dto.DateTime);
        }

        throw StudioException.BadRequest($"'{name}' must be a date (yyyy-MM-dd).");
    }

    private async Task<(List<Mb.Class> Classes, bool Complete)> ReadClassesAsync(
        SiteInfo site, DateOnly start, DateOnly end, bool shopperView, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        // Ask one day wider on each side and filter locally by the site-local date.
        var from = Day(start.AddDays(-1));
        var to = Day(end.AddDays(1));
        return await MindbodyGateway.PagesAsync<Mb.Class>(async (offset, limit) =>
        {
            var response = await _mb.StaffAsync(token => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = from,
                RequestEndDateTime = to,
                RequestClassIds = classIds,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = shopperView,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (response.Classes, response.PaginationResponse?.TotalResults);
        }, MaxPages);
    }

    // ---------------------------------------------------------------- 2. session times

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken requestAborted)
    {
        if (sessionTypeId is null)
        {
            throw StudioException.BadRequest("'sessionTypeId' is required.");
        }

        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var site = await _mb.GetSiteAsync(ct);
        var today = site.Today(_mb.Clock);
        var start = ParseDate(from, "from") ?? today;
        var end = ParseDate(to, "to") ?? start.AddDays(7);
        if (end < start)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }

        if (end.DayNumber - start.DayNumber + 1 > MaxSlotRangeDays)
        {
            throw StudioException.BadRequest($"The range may cover at most {MaxSlotRangeDays} days.");
        }

        var sessionType = await FindAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);

        var times = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId.Value],
            RequestLimit = 1,
        }, cancellationToken: ct), ct);

        // The per-type list carries the full set (the merged list is paged).
        var grid = times.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == sessionTypeId.Value)?.ActiveSessionTimes
                   ?? times.ActiveSessionTimes;
        var timesOfDay = new List<TimeOnly>();
        foreach (var raw in grid ?? [])
        {
            if (!TimeOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            {
                _logger.LogWarning("Unparseable Mindbody session time '{Value}'", raw);
                throw StudioException.Unavailable("The studio system returned session times in an unexpected format.");
            }

            timesOfDay.Add(t);
        }

        timesOfDay.Sort();
        var slots = new List<SlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var t in timesOfDay.Distinct())
            {
                var wall = day.ToDateTime(t);
                if (site.Zone.IsInvalidTime(wall))
                {
                    continue;
                }

                var s = site.FromWall(wall);

                slots.Add(new SlotDto(s, s.Add(length)));
            }
        }

        return new SlotListResponse(sessionTypeId.Value, start, end, slots);
    }

    private async Task<Mb.SessionType> FindAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, complete) = await MindbodyGateway.PagesAsync<Mb.SessionType>(async (offset, limit) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, MaxPages);

        var found = types.FirstOrDefault(t => t.Id == sessionTypeId && IsAppointmentType(t));
        if (found is null)
        {
            if (!complete)
            {
                throw StudioException.Unavailable("The session type could not be verified right now; try again.");
            }

            throw StudioException.NotFound($"Session type {sessionTypeId} is not a bookable one-to-one session type.");
        }

        return found;
    }

    private static bool IsAppointmentType(Mb.SessionType t) =>
        t.Type is { } type && string.Equals(type.Value, "Appointment", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- 3a. studio client

    private static string? Missing(ClientDetailsRequest d)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        return missing.Count == 0 ? null : string.Join(", ", missing);
    }

    private async Task<StudioClient?> FindReadyClientAsync(string userName, CancellationToken ct) =>
        await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName && c.State == StudioClient.Ready, ct);

    /// <summary>The caller's studio client; created once, at the first booking, from their eShop identity and the details given then.</summary>
    private async Task<string> EnsureClientAsync(string userName, ClientDetailsRequest details, CancellationToken ct)
    {
        var ready = await FindReadyClientAsync(userName, ct);
        if (ready?.MindbodyClientId is { } existingId)
        {
            return existingId;
        }

        var missing = Missing(details);
        if (missing is not null)
        {
            throw StudioException.BadRequest($"This is your first booking with the studio; these details are required: {missing}.");
        }

        var (first, last) = Names(userName, details);
        var email = userName.Contains('@') ? userName : null;

        await ValidateHomeLocationAsync(details.HomeLocationId!.Value, ct);
        var referral = await ValidateReferralAsync(details.ReferredBy!, ct);

        // Claim first: the primary key (user name) refuses a second concurrent creation.
        var row = new StudioClient { UserName = userName, State = StudioClient.Creating, HomeLocationId = details.HomeLocationId.Value };
        _db.StudioClients.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(row).State = EntityState.Detached;
            return await WaitForOtherCreationAsync(userName, first, last, email, ct);
        }

        try
        {
            var response = await _mb.StaffAsync(token => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new Mb.AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = details.StreetAddress!.Trim(),
                    City = details.City!.Trim(),
                    State = details.State!.Trim(),
                    PostalCode = details.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(details.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = details.MobilePhone!.Trim(),
                    ReferredBy = referral,
                    HomeLocation = new Mb.Location { Id = details.HomeLocationId.Value },
                },
            }, MindbodyGateway.NoRetry, ct), ct, write: true);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new MindbodyUnknownOutcomeException("The studio system did not return the new client.");
            }

            await MarkClientReadyAsync(row, id, ct);
            return id;
        }
        catch (MindbodyRefusedException refused)
        {
            // Already a client of the studio under this name and email (or the first call landed): adopt it.
            var adopted = await FindDuplicateAsync(first, last, email, ct);
            if (adopted is not null)
            {
                await MarkClientReadyAsync(row, adopted, ct);
                return adopted;
            }

            await ReleaseClientClaimAsync(row);
            throw StudioException.Conflict($"The studio could not register you: {refused.Message}");
        }
        catch (MindbodyUnknownOutcomeException)
        {
            // The connection failed: the client may exist. Settle it here by looking it up.
            using var settle = MindbodyGateway.ReconcileBudget();
            string? found = null;
            try
            {
                found = await FindDuplicateAsync(first, last, email, settle.Token);
            }
            catch (StudioException)
            {
            }

            if (found is not null)
            {
                await MarkClientReadyAsync(row, found, ct);
                return found;
            }

            // Still unknown: the claim stays in state Creating and is settled by the next attempt.
            throw StudioException.Unavailable("Registering you with the studio is taking too long; please try again in a moment.");
        }
    }

    private async Task<string> WaitForOtherCreationAsync(string userName, string first, string last, string? email, CancellationToken ct)
    {
        for (var i = 0; i < 10; i++)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is null)
            {
                throw StudioException.Unavailable("Your studio registration was just reset; please try again.");
            }

            if (row.State == StudioClient.Ready && row.MindbodyClientId is { } id)
            {
                return id;
            }

            if (DateTimeOffset.UtcNow - row.CreatedAt > StaleClaim)
            {
                // Left behind by an attempt whose outcome was never settled: settle it from Mindbody.
                var found = await FindDuplicateAsync(first, last, email, ct);
                if (found is not null)
                {
                    var tracked = await _db.StudioClients.FirstAsync(c => c.UserName == userName, ct);
                    await MarkClientReadyAsync(tracked, found, ct);
                    return found;
                }

                var stale = await _db.StudioClients.FirstAsync(c => c.UserName == userName, ct);
                await ReleaseClientClaimAsync(stale);
                throw StudioException.Unavailable("Your studio registration did not complete; please try again.");
            }

            await Task.Delay(500, ct);
        }

        throw StudioException.Unavailable("Your studio registration is still in progress; please try again in a moment.");
    }

    private async Task MarkClientReadyAsync(StudioClient row, string mindbodyClientId, CancellationToken ct)
    {
        row.MindbodyClientId = mindbodyClientId;
        row.State = StudioClient.Ready;
        // Recording must survive the request being aborted: the client now exists in Mindbody.
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseClientClaimAsync(StudioClient row)
    {
        try
        {
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not release the studio client claim");
        }
    }

    private async Task<string?> FindDuplicateAsync(string first, string last, string? email, CancellationToken ct)
    {
        if (email is null)
        {
            return null;
        }

        var r = await _mb.StaffAsync(token => _mb.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestFirstName = first,
            RequestLastName = last,
            RequestEmail = email,
        }, cancellationToken: ct), ct);
        return r.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Id))?.Id;
    }

    private async Task ValidateHomeLocationAsync(int locationId, CancellationToken ct)
    {
        var (locations, complete) = await MindbodyGateway.PagesAsync<Mb.Location>(async (offset, limit) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, MaxPages);

        if (locations.All(l => l.Id != locationId))
        {
            if (!complete)
            {
                throw StudioException.Unavailable("The home location could not be verified right now; try again.");
            }

            throw StudioException.BadRequest($"Location {locationId} is not one of the studio's locations.");
        }
    }

    private async Task<string> ValidateReferralAsync(string referredBy, CancellationToken ct)
    {
        var r = await _mb.StaffAsync(token => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
        }, cancellationToken: ct), ct);
        var match = r.ReferralTypes?.FirstOrDefault(t => string.Equals(t, referredBy.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw StudioException.BadRequest(
            $"'{referredBy}' is not one of the studio's referral sources: {string.Join(", ", r.ReferralTypes ?? [])}.");
    }

    // The JWT carries only the user name, so the studio's mandatory name fields come from the first-booking
    // request when given, else from the user name.
    private static (string First, string Last) Names(string userName, ClientDetailsRequest d)
    {
        var first = d.FirstName?.Trim();
        var last = d.LastName?.Trim();
        if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last))
        {
            return (first, last);
        }

        var local = userName.Split('@')[0];
        var parts = local.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        var f = string.IsNullOrEmpty(first) ? Cap(parts.Length > 0 ? parts[0] : local) : first;
        var l = string.IsNullOrEmpty(last) ? (parts.Length > 1 ? Cap(string.Join(' ', parts.Skip(1))) : "Shopper") : last;
        return (string.IsNullOrEmpty(f) ? "Shopper" : f, l);
    }

    // ---------------------------------------------------------------- claims

    private async Task<(StudioBooking Row, bool Owned)> ClaimAsync(StudioBooking fresh, CancellationToken ct)
    {
        _db.StudioBookings.Add(fresh);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (fresh, true);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(fresh).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookings.FirstAsync(b => b.Id == fresh.Id, ct);
        if (existing.State == StudioBooking.Cancelled)
        {
            // A new booking of something cancelled earlier: re-claim by an optimistic update.
            existing.State = StudioBooking.Pending;
            existing.MindbodyBookingId = null;
            existing.PartnerExternalId = fresh.PartnerExternalId;
            existing.StartTime = fresh.StartTime;
            existing.EndTime = fresh.EndTime;
            existing.StaffId = fresh.StaffId;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            existing.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
                return (existing, true);
            }
            catch (DbUpdateConcurrencyException)
            {
                await _db.Entry(existing).ReloadAsync(ct);
            }
        }

        return (existing, false);
    }

    private async Task SetStateAsync(StudioBooking row, string state, long? bookingId = null)
    {
        row.State = state;
        if (bookingId.HasValue)
        {
            row.MindbodyBookingId = bookingId;
        }

        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.Version++;
        // Recording must survive an aborted request: Mindbody has already acted.
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static BookingResponse ToResponse(StudioBooking b) =>
        new(b.Kind, b.MindbodyBookingId ?? 0, b.StartTime, b.EndTime, b.ClassId, b.SessionTypeId, b.LocationId);

    /// <summary>claim -> Mindbody call -> record. <paramref name="find"/> re-reads Mindbody to see whether the booking exists.</summary>
    private async Task<BookingResponse> ExecuteBookingAsync(
        StudioBooking fresh, Func<CancellationToken, Task<long?>> find, Func<CancellationToken, Task<long>> book, CancellationToken ct)
    {
        var (row, owned) = await ClaimAsync(fresh, ct);
        if (!owned)
        {
            if (row.State == StudioBooking.Confirmed)
            {
                // The app re-sent a request that already succeeded: same success.
                return ToResponse(row);
            }

            if (row.State == StudioBooking.Cancelling)
            {
                throw StudioException.Conflict("This booking is being cancelled.");
            }

            var existingId = await find(ct);
            if (existingId is not null)
            {
                await SetStateAsync(row, StudioBooking.Confirmed, existingId);
                return ToResponse(row);
            }

            if (DateTimeOffset.UtcNow - row.UpdatedAt < StaleClaim)
            {
                throw StudioException.Unavailable("This booking is already being processed; please retry in a moment.");
            }

            // Left Pending by an attempt whose outcome never got settled, and Mindbody has no such booking: take it over.
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw StudioException.Unavailable("This booking is already being processed; please retry in a moment.");
            }
        }

        try
        {
            // Already booked on the Mindbody side (made elsewhere, or our record was lost)? Then there is nothing to book.
            var present = await find(ct);
            if (present is not null)
            {
                await SetStateAsync(row, StudioBooking.Confirmed, present);
                return ToResponse(row);
            }

            var id = await book(ct);
            await SetStateAsync(row, StudioBooking.Confirmed, id);
            return ToResponse(row);
        }
        catch (MindbodyRefusedException)
        {
            // Maybe it is refused because the booking is already there (a retry after a lost answer): settle by looking.
            long? already = null;
            try
            {
                already = await find(ct);
            }
            catch (StudioException)
            {
            }

            if (already is not null)
            {
                await SetStateAsync(row, StudioBooking.Confirmed, already);
                return ToResponse(row);
            }

            await SetStateAsync(row, StudioBooking.Cancelled);
            throw;
        }
        catch (MindbodyUnknownOutcomeException)
        {
            long? found = null;
            using (var settle = MindbodyGateway.ReconcileBudget())
            {
                try
                {
                    found = await find(settle.Token);
                }
                catch (StudioException)
                {
                }
            }

            if (found is not null)
            {
                await SetStateAsync(row, StudioBooking.Confirmed, found);
                return ToResponse(row);
            }

            // Still unknown: the claim stays Pending and is settled by the next request for the same booking.
            throw;
        }
    }

    // ---------------------------------------------------------------- 3b. class booking

    public async Task<BookingResponse> BookClassAsync(string userName, ClassBookingRequest request, CancellationToken requestAborted)
    {
        if (request.ClassId is null)
        {
            throw StudioException.BadRequest("'classId' is required.");
        }

        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var site = await _mb.GetSiteAsync(ct);
        var clientId = await EnsureClientAsync(userName, request, ct);
        var (cls, start, end) = await ResolveClassAsync(site, request.ClassId.Value, request.StartTime, shopperView: true, ct);
        return await BookClassForClientAsync(site, clientId, cls, start, end, ct);
    }

    public async Task<BookingResponse> BookClassForShopperAsync(AdminClassBookingRequest request, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
        {
            throw StudioException.BadRequest("'shopper' is required.");
        }

        if (request.ClassId is null)
        {
            throw StudioException.BadRequest("'classId' is required.");
        }

        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var site = await _mb.GetSiteAsync(ct);
        var shopper = await FindReadyClientAsync(request.Shopper.Trim(), ct);
        if (shopper?.MindbodyClientId is not { } clientId)
        {
            throw StudioException.NotFound($"'{request.Shopper}' is not a client of the studio yet; they register with their first booking.");
        }

        var (cls, start, end) = await ResolveClassAsync(site, request.ClassId.Value, request.StartTime, shopperView: false, ct);
        return await BookClassForClientAsync(site, clientId, cls, start, end, ct);
    }

    private async Task<(Mb.Class Class, DateTimeOffset Start, DateTimeOffset End)> ResolveClassAsync(
        SiteInfo site, int classId, DateTimeOffset? hint, bool shopperView, CancellationToken ct)
    {
        DateOnly from, to;
        if (hint is { } h)
        {
            var day = DateOnly.FromDateTime(site.ToWall(h));
            from = day.AddDays(-1);
            to = day.AddDays(1);
        }
        else
        {
            from = site.Today(_mb.Clock);
            to = from.AddDays(60);
        }

        var (classes, _) = await ReadClassesAsync(site, from, to, shopperView, [classId], ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null || cls.EndDateTime is null)
        {
            throw StudioException.NotFound($"Class {classId} is not on the timetable.");
        }

        var start = site.FromWall(cls.StartDateTime.Value);
        var end = site.FromWall(cls.EndDateTime.Value);
        var now = _mb.Clock.GetUtcNow();
        if (cls.IsCanceled == true)
        {
            throw StudioException.Conflict("This class has been cancelled.");
        }

        if (shopperView && cls.Active != true)
        {
            throw StudioException.NotFound($"Class {classId} is not open for booking.");
        }

        if (start <= now)
        {
            throw StudioException.Conflict("This class has already started.");
        }

        if (IsFull(cls))
        {
            throw StudioException.Conflict("This class is full.");
        }

        return (cls, start, end);
    }

    private Task<BookingResponse> BookClassForClientAsync(
        SiteInfo site, string clientId, Mb.Class cls, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var fresh = new StudioBooking
        {
            Id = $"class:{BaseKey(clientId)}:{classId}",
            Kind = StudioBooking.ClassKind,
            MindbodyClientId = clientId,
            ClassId = classId,
            LocationId = cls.Location?.Id,
            StartTime = start,
            EndTime = end,
            PartnerExternalId = Partner($"class:{BaseKey(clientId)}:{classId}"),
        };

        return ExecuteBookingAsync(fresh,
            find: async c => await FindClassVisitAsync(site, clientId, classId, start, c),
            book: async c =>
            {
                var response = await _mb.StaffAsync(token => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new Mb.AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, MindbodyGateway.NoRetry, c), c, write: true);
                var visit = response.Visit?.Id;
                if (visit is null)
                {
                    // Booked on a waitlist or an answer without a visit: do not report a place we cannot name.
                    throw new MindbodyRefusedException(HttpStatusCode.Conflict, null, "The class could not be booked (no place was reserved).");
                }

                return Convert.ToInt64(visit.Value, CultureInfo.InvariantCulture);
            },
            ct);
    }

    private async Task<long?> FindClassVisitAsync(SiteInfo site, string clientId, int classId, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(site.ToWall(start));
        var visits = await ReadScheduleAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    private async Task<List<Mb.VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (visits, complete) = await MindbodyGateway.PagesAsync<Mb.VisitWithWaitlistInfo>(async (offset, limit) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = Day(from),
                RequestEndDate = Day(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, MaxPages);

        if (!complete)
        {
            throw StudioException.Unavailable("The schedule could not be read completely; try again.");
        }

        return visits;
    }

    // ---------------------------------------------------------------- 3c. appointment booking

    public async Task<BookingResponse> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken requestAborted)
    {
        if (request.SessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (request.LocationId is null) throw StudioException.BadRequest("'locationId' is required.");
        if (request.StartTime is null) throw StudioException.BadRequest("'startTime' is required.");

        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var site = await _mb.GetSiteAsync(ct);
        var sessionType = await FindAppointmentSessionTypeAsync(request.SessionTypeId.Value, ct);
        var clientId = await EnsureClientAsync(userName, request, ct);

        var wall = site.ToWall(request.StartTime.Value);
        var start = site.FromWall(wall);
        if (start <= _mb.Clock.GetUtcNow())
        {
            throw StudioException.BadRequest("'startTime' must be in the future.");
        }

        var day = DateOnly.FromDateTime(wall);
        var availabilities = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [request.SessionTypeId.Value],
            RequestLocationIds = [request.LocationId.Value],
            RequestStartDate = Day(day),
            RequestEndDate = Day(day),
            RequestLimit = 100,
        }, cancellationToken: ct), ct);

        // The start must fall in a window a trainer is bookable in at this location (BookableEndDateTime is the last start).
        Mb.Availability? match = null;
        foreach (var a in (availabilities.Availabilities ?? []).OrderBy(a => a.Staff?.Id))
        {
            if (a.StartDateTime is null || a.Staff?.Id is null || a.Location?.Id != request.LocationId)
            {
                continue;
            }

            var last = a.BookableEndDateTime ?? a.EndDateTime;
            if (last is null)
            {
                continue;
            }

            if (wall >= a.StartDateTime.Value.DateTime && wall <= last.Value.DateTime)
            {
                match = a;
                break;
            }
        }

        if (match is null)
        {
            if (availabilities.PaginationResponse?.TotalResults > 100)
            {
                throw StudioException.Unavailable("Availability could not be checked completely; try again.");
            }

            throw StudioException.Conflict("No trainer is available at that location for that start time.");
        }

        var staffId = match.Staff!.Id!.Value;
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        var locationId = request.LocationId.Value;
        var sessionTypeId = request.SessionTypeId.Value;
        var bookingKey = $"appointment:{BaseKey(clientId)}:{sessionTypeId}:{locationId}:{start.UtcDateTime:yyyyMMddHHmm}";
        var fresh = new StudioBooking
        {
            Id = bookingKey,
            Kind = StudioBooking.AppointmentKind,
            MindbodyClientId = clientId,
            SessionTypeId = sessionTypeId,
            LocationId = locationId,
            StaffId = staffId,
            StartTime = start,
            EndTime = start.Add(length),
            PartnerExternalId = Partner(bookingKey),
        };

        return await ExecuteBookingAsync(fresh,
            find: c => FindAppointmentAsync(site, clientId, day, () => fresh.PartnerExternalId, c),
            book: async c =>
            {
                var response = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new Mb.AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = sessionTypeId,
                        StaffId = staffId,
                        // The real instant: Mindbody reads the SDK's UTC date-time and shows it back in the site zone.
                        StartDateTime = start,
                        PartnerExternalId = fresh.PartnerExternalId,
                    },
                }, MindbodyGateway.NoRetry, c), c, write: true);
                var id = response.Appointment?.Id;
                if (id is null)
                {
                    throw new MindbodyUnknownOutcomeException("The studio system did not return the appointment.");
                }

                if (response.Appointment!.StartDateTime is { } returned && returned.DateTime != wall)
                {
                    _logger.LogWarning("Appointment start differs from the requested one: requested {Wall} got {Returned}", wall, returned.DateTime);
                }

                return id.Value;
            },
            ct);
    }

    private async Task<long?> FindAppointmentAsync(SiteInfo site, string clientId, DateOnly day, Func<string> partner, CancellationToken ct)
    {
        var appointments = await ReadAppointmentsAsync(clientId, day.AddDays(-1), day.AddDays(1), null, ct);
        var p = partner();
        return appointments.FirstOrDefault(a => a.PartnerExternalId == p && !IsCancelledStatus(a.Status))?.Id;
    }

    private static bool IsCancelledStatus(Mb.Enums.Status? s) =>
        s is not null && (s == Mb.Enums.Status.Cancelled || s == Mb.Enums.Status.LateCancelled);

    private async Task<List<Mb.Appointment>> ReadAppointmentsAsync(
        string? clientId, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var (items, complete) = await MindbodyGateway.PagesAsync<Mb.Appointment>(async (offset, limit) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = Day(from),
                RequestEndDate = Day(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, MaxPages);

        if (!complete)
        {
            throw StudioException.Unavailable("Appointments could not be read completely; try again.");
        }

        return items;
    }

    // ---------------------------------------------------------------- 4. cancel

    public async Task CancelClassBookingAsync(string userName, long bookingId, CancellationToken requestAborted)
    {
        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var site = await _mb.GetSiteAsync(ct);
        var clientId = (await FindReadyClientAsync(userName, ct))?.MindbodyClientId
                       ?? throw StudioException.NotFound("Booking not found.");

        var row = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.Kind == StudioBooking.ClassKind && b.MindbodyBookingId == bookingId && b.MindbodyClientId == clientId, ct);
        if (row is null)
        {
            // Not booked through this app: it is still the caller's only if it is in their own schedule.
            var today = site.Today(_mb.Clock);
            var visits = await ReadScheduleAsync(clientId, today.AddDays(-1), today.AddDays(120), ct);
            var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null && v.StartDateTime is not null);
            if (visit is null)
            {
                throw StudioException.NotFound("Booking not found.");
            }

            var s = site.FromWall(visit.StartDateTime!.Value);
            var fresh = new StudioBooking
            {
                Id = $"class:{BaseKey(clientId)}:{visit.ClassId}",
                Kind = StudioBooking.ClassKind,
                MindbodyClientId = clientId,
                ClassId = visit.ClassId,
                State = StudioBooking.Confirmed,
                MindbodyBookingId = bookingId,
                StartTime = s,
                EndTime = visit.EndDateTime is { } e ? site.FromWall(e) : s,
                PartnerExternalId = Partner($"class:{BaseKey(clientId)}:{visit.ClassId}"),
            };
            var (claimed, owned) = await ClaimAsync(fresh, ct);
            row = claimed;
            if (!owned && row.MindbodyBookingId != bookingId)
            {
                throw StudioException.NotFound("Booking not found.");
            }
        }

        await CancelAsync(row,
            stillBooked: async c => await FindClassVisitAsync(site, clientId, row.ClassId!.Value, row.StartTime, c) is not null,
            cancel: async c => await _mb.StaffAsync(token => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new Mb.RemoveClientFromClassRequest
                {
                    ClientId = clientId,
                    ClassId = row.ClassId!.Value,
                    VisitId = checked((int)bookingId),
                },
            }, MindbodyGateway.NoRetry, c), c, write: true),
            ct);
    }

    public async Task CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken requestAborted)
    {
        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var site = await _mb.GetSiteAsync(ct);
        var clientId = (await FindReadyClientAsync(userName, ct))?.MindbodyClientId
                       ?? throw StudioException.NotFound("Booking not found.");

        var row = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.Kind == StudioBooking.AppointmentKind && b.MindbodyBookingId == bookingId && b.MindbodyClientId == clientId, ct);
        if (row is null)
        {
            var today = site.Today(_mb.Clock);
            var all = await ReadAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(120), null, ct);
            var appt = all.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId && a.StartDateTime is not null);
            if (appt is null)
            {
                throw StudioException.NotFound("Booking not found.");
            }

            var s = site.FromWall(appt.StartDateTime!.Value);
            var fresh = new StudioBooking
            {
                Id = $"appointment:{BaseKey(clientId)}:external:{bookingId}",
                Kind = StudioBooking.AppointmentKind,
                MindbodyClientId = clientId,
                State = IsCancelledStatus(appt.Status) ? StudioBooking.Cancelled : StudioBooking.Confirmed,
                MindbodyBookingId = bookingId,
                StartTime = s,
                EndTime = appt.EndDateTime is { } e ? site.FromWall(e) : s,
                PartnerExternalId = Partner($"appointment:{BaseKey(clientId)}:external:{bookingId}"),
            };
            var (claimed, _) = await ClaimAsync(fresh, ct);
            row = claimed;
            if (row.MindbodyBookingId != bookingId)
            {
                throw StudioException.NotFound("Booking not found.");
            }
        }

        var day = DateOnly.FromDateTime(site.ToWall(row.StartTime));
        await CancelAsync(row,
            stillBooked: async c =>
            {
                var found = await ReadAppointmentsAsync(clientId, day.AddDays(-1), day.AddDays(1), null, c);
                var a = found.FirstOrDefault(x => x.Id == bookingId);
                return a is not null && !IsCancelledStatus(a.Status);
            },
            cancel: async c => await _mb.StaffAsync(token => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new Mb.UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, MindbodyGateway.NoRetry, c), c, write: true),
            ct);
    }

    /// <summary>
    /// Cancelling twice is the same success: the app re-sends on a timeout and treats anything but a success as failure.
    /// </summary>
    private async Task CancelAsync(
        StudioBooking row, Func<CancellationToken, Task<bool>> stillBooked, Func<CancellationToken, Task> cancel, CancellationToken ct)
    {
        if (row.State == StudioBooking.Cancelled)
        {
            return;
        }

        if (row.State == StudioBooking.Pending)
        {
            throw StudioException.Conflict("This booking is still being confirmed; try again in a moment.");
        }

        if (row.State == StudioBooking.Cancelling && !await stillBooked(ct))
        {
            await SetStateAsync(row, StudioBooking.Cancelled);
            return;
        }

        if (row.StartTime <= _mb.Clock.GetUtcNow())
        {
            throw StudioException.Conflict("This booking has already started and can no longer be cancelled.");
        }

        if (row.State == StudioBooking.Confirmed)
        {
            // Claim the cancellation with an optimistic update: a concurrent second DELETE loses here.
            row.State = StudioBooking.Cancelling;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                await _db.Entry(row).ReloadAsync(ct);
                if (row.State == StudioBooking.Cancelled)
                {
                    return;
                }

                throw StudioException.Unavailable("This booking is already being cancelled; please retry in a moment.");
            }
        }

        try
        {
            await cancel(ct);
            await SetStateAsync(row, StudioBooking.Cancelled);
        }
        catch (MindbodyRefusedException)
        {
            // Maybe it is refused because it is already gone.
            if (!await SafeStillBookedAsync(stillBooked))
            {
                await SetStateAsync(row, StudioBooking.Cancelled);
                return;
            }

            await SetStateAsync(row, StudioBooking.Confirmed);
            throw;
        }
        catch (MindbodyUnknownOutcomeException)
        {
            if (!await SafeStillBookedAsync(stillBooked))
            {
                await SetStateAsync(row, StudioBooking.Cancelled);
                return;
            }

            // Still unknown: the row stays Cancelling and the next DELETE settles it.
            throw;
        }
    }

    private static async Task<bool> SafeStillBookedAsync(Func<CancellationToken, Task<bool>> stillBooked)
    {
        using var settle = MindbodyGateway.ReconcileBudget();
        try
        {
            return await stillBooked(settle.Token);
        }
        catch (StudioException)
        {
            return true;
        }
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken requestAborted)
    {
        using var budget = _mb.Budget(requestAborted);
        var ct = budget.Token;
        var (staff, complete) = await MindbodyGateway.PagesAsync<Mb.Staff>(async (offset, limit) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, MaxPages);

        var trainers = staff.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email,
            s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
            s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
        return new TrainerListResponse(trainers, complete);
    }
}
