using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features: classes, session times, booking, cancelling and trainers.</summary>
public class StudioService
{
    /// <summary>A claim left Pending longer than this is settled against the studio before anything is retried.</summary>
    private static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(30);
    private const int MaxRangeDays = 31;
    private const int LookupDays = 92;

    private readonly MindbodyGateway _mb;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, AppIdentityDbContext db, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // =============================================================== F1 classes

    public async Task<StudioClassListDto> ListClassesAsync(string? userName, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = DateOnly.FromDateTime(_mb.TodayAtSite(zone));
        var start = from ?? today;
        var end = to ?? (from.HasValue ? from.Value : today).AddDays(from.HasValue ? 0 : 7);
        if (from.HasValue && !to.HasValue) end = start;
        if (end < start) throw StudioException.BadRequest("invalid_range", "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays)
            throw StudioException.BadRequest("range_too_long", $"Ask for at most {MaxRangeDays} days at a time.");

        string? clientId = null;
        if (!string.IsNullOrEmpty(userName))
        {
            var user = await _users.FindByNameAsync(userName);
            if (user != null)
            {
                var sc = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
                if (sc?.State == StudioClient.ACTIVE) clientId = sc.MindbodyClientId;
            }
        }

        var key = $"studio:classes:{start:O}:{end:O}:{clientId}";
        var result = await _mb.CachedShort(key, TimeSpan.FromSeconds(30), async () =>
        {
            var r = await FetchClasses(start, end, null, clientId, zone, ct);
            var now = _mb.UtcNow;
            var list = r.Items.Where(c => IsBookableByShopper(c, zone, now)).Select(c => ToDto(c, zone))
                .OrderBy(c => c.StartTime).ToList();
            return new StudioClassListDto(list, r.IsComplete, r.TotalResults);
        });
        return result;
    }

    private Task<PagedResult<Class>> FetchClasses(DateOnly start, DateOnly end, IReadOnlyList<int>? classIds,
        string? clientId, TimeZoneInfo zone, CancellationToken ct)
        => _mb.Walk<Class>(async (limit, offset) =>
        {
            var resp = await _mb.WithStaff("GetClasses", token => _mb.Client.ClassApi.GetClasses(
                new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    RequestStartDateTime = MindbodyGateway.AtSite(start.ToDateTime(TimeOnly.MinValue), zone),
                    RequestEndDateTime = MindbodyGateway.AtSite(end.ToDateTime(TimeOnly.MinValue), zone),
                    RequestClassIds = classIds,
                    RequestClientId = clientId,
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (resp.Classes, resp.PaginationResponse);
        });

    /// <summary>What a shopper can attend: shown to clients, not cancelled, not over, with a place left.</summary>
    private static bool IsBookableByShopper(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active != true || c.IsCanceled == true) return false;
        if (MindbodyGateway.AtSite(c.EndDateTime.Value, zone) <= now) return false;
        return !IsFull(c);
    }

    private static bool IsFull(Class c)
        => c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked.Value >= c.MaxCapacity.Value;

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
        => new(c.Id!.Value, c.ClassDescription?.Name,
            MindbodyGateway.AtSite(c.StartDateTime!.Value, zone), MindbodyGateway.AtSite(c.EndDateTime!.Value, zone),
            c.Location?.Id, c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name,
            c.MaxCapacity.HasValue && c.TotalBooked.HasValue ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null);

    // ================================================================ F2 slots

    public async Task<StudioSlotListDto> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw StudioException.BadRequest("missing_session_type", "'sessionTypeId' is required.");
        if (from is null || to is null) throw StudioException.BadRequest("missing_range", "'from' and 'to' dates are required.");
        if (to < from) throw StudioException.BadRequest("invalid_range", "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxRangeDays)
            throw StudioException.BadRequest("range_too_long", $"Ask for at most {MaxRangeDays} days at a time.");

        var types = await _mb.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null || type.Type is null || !type.Type.Is("Appointment"))
            throw StudioException.NotFound("unknown_session_type", "That is not a session type the studio offers.");
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var zone = await _mb.GetSiteZoneAsync(ct);
        var times = await _mb.WithStaff("GetActiveSessionTimes", token => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestSessionTypeIds = [sessionTypeId.Value],
            }, cancellationToken: ct), ct);

        // the per-session-type list is complete; the merged top-level list is the one that paginates
        var starts = times.SessionTypeActiveSessionTimes?
            .Where(s => s.SessionTypeId == sessionTypeId)
            .SelectMany(s => s.ActiveSessionTimes ?? [])
            .Select(s => TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) ? (TimeSpan?)t : null)
            .Where(t => t.HasValue).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList() ?? [];

        var now = _mb.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var t in starts)
            {
                var wall = day.ToDateTime(TimeOnly.MinValue) + t;
                var start = MindbodyGateway.AtSite(wall, zone);
                if (start <= now) continue;
                slots.Add(new StudioSlotDto(start, start.AddMinutes(minutes)));
            }
        }
        return new StudioSlotListDto(sessionTypeId.Value, type.Name, slots);
    }

    // ============================================================ F5 trainers

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var r = await _mb.Walk<Staff>(async (limit, offset) =>
        {
            var resp = await _mb.WithStaff("GetStaff", token => _mb.Client.StaffApi.GetStaff(
                new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestIncludeInactive = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (resp.StaffMembers, resp.PaginationResponse);
        });
        var list = r.Items.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email,
            s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
            s.AppointmentInstructor, s.ClassTeacher, s.Bio)).ToList();
        return new StudioTrainerListDto(list, r.IsComplete, r.TotalResults);
    }

    // ============================================================= F3a client

    /// <summary>The store refused a second claim on the same primary key (SQL Server raises DbUpdateException, the in-memory store ArgumentException).</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrEmpty(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw StudioException.NotFound("unknown_user", "No such shopper.");
    }

    /// <summary>The caller's studio client, created once, from their eShop identity and the first-booking details.</summary>
    private async Task<StudioClient> EnsureClientAsync(ApplicationUser user, NewClientDetails? d, CancellationToken ct)
    {
        var existing = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
        if (existing?.State == StudioClient.ACTIVE) return existing;

        if (existing is null)
        {
            // validate everything before anything is claimed or sent
            await ValidateDetailsAsync(user, d, ct);
            var claim = new StudioClient
            {
                UserId = user.Id,
                State = StudioClient.PENDING,
                HomeLocationId = d!.HomeLocationId!.Value,
                Email = user.Email ?? string.Empty,
                FirstName = d.FirstName!.Trim(),
                LastName = d.LastName!.Trim(),
            };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                // a concurrent first booking (or the app's own retry) claimed it first
                _db.Entry(claim).State = EntityState.Detached;
                var other = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
                if (other?.State == StudioClient.ACTIVE) return other;
                throw StudioException.Conflict("profile_in_progress", "Your studio profile is being created; retry in a moment.");
            }
            return await CreateClientAsync(claim, d, reconcile: false, ct);
        }

        // our own earlier attempt never finished
        if (_mb.UtcNow - existing.CreatedAt < PendingGrace)
            throw StudioException.Conflict("profile_in_progress", "Your studio profile is being created; retry in a moment.");
        await ValidateDetailsAsync(user, d, ct, existing);
        return await CreateClientAsync(existing, d, reconcile: true, ct);
    }

    private async Task ValidateDetailsAsync(ApplicationUser user, NewClientDetails? d, CancellationToken ct, StudioClient? pending = null)
    {
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        d ??= new NewClientDetails();
        if (d.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        Need("firstName", d.FirstName); Need("lastName", d.LastName);
        Need("addressLine1", d.AddressLine1); Need("city", d.City); Need("state", d.State);
        Need("postalCode", d.PostalCode); Need("dateOfBirth", d.DateOfBirth);
        Need("mobilePhone", d.MobilePhone); Need("referralSource", d.ReferralSource);
        if (missing.Count > 0)
            throw StudioException.BadRequest("missing_client_details",
                "A first booking needs these details: " + string.Join(", ", missing) + ".");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.BadRequest("missing_email", "Your account has no e-mail address; the studio needs one.");
        if (!TryParseBirthDate(d.DateOfBirth, out _))
            throw StudioException.BadRequest("invalid_date_of_birth", "'dateOfBirth' must be a past date in the form yyyy-MM-dd.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest("unknown_location", "That is not one of the studio's locations.");
        var referrals = await _mb.GetReferralTypesAsync(ct);
        if (!referrals.Contains(d.ReferralSource!.Trim(), StringComparer.OrdinalIgnoreCase))
            throw StudioException.BadRequest("unknown_referral_source",
                "'referralSource' must be one of: " + string.Join(", ", referrals) + ".");

        // anything else the studio demands of every new client that this request does not carry
        var required = await _mb.GetRequiredClientFieldsAsync(ct);
        var provided = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["FirstName"] = d.FirstName, ["LastName"] = d.LastName, ["AddressLine1"] = d.AddressLine1,
            ["City"] = d.City, ["State"] = d.State, ["PostalCode"] = d.PostalCode, ["BirthDate"] = d.DateOfBirth,
            ["MobilePhone"] = d.MobilePhone, ["ReferredBy"] = d.ReferralSource, ["Email"] = user.Email,
            ["HomeLocation"] = d.HomeLocationId?.ToString(CultureInfo.InvariantCulture),
        };
        var unmet = required.Where(r => provided.TryGetValue(r, out var v) && string.IsNullOrWhiteSpace(v)).ToList();
        if (unmet.Count > 0)
            throw StudioException.BadRequest("missing_client_details", "The studio also needs: " + string.Join(", ", unmet) + ".");
    }

    private bool TryParseBirthDate(string? s, out DateTime date)
    {
        date = default;
        if (!DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return false;
        var today = _mb.UtcNow.UtcDateTime.Date;
        return date < today && date > today.AddYears(-120);
    }

    private async Task<StudioClient> CreateClientAsync(StudioClient claim, NewClientDetails d, bool reconcile, CancellationToken ct)
    {
        // an earlier attempt whose outcome was never settled may already have created the client
        if (reconcile)
        {
            var found = await FindClientByDuplicatesAsync(claim, ct);
            if (found is not null) return await ActivateAsync(claim, found.Value.Id, found.Value.UniqueId, ct);
        }
        else
        {
            var dup = await FindClientByDuplicatesAsync(claim, ct, anyone: true);
            if (dup is not null)
            {
                await ReleaseClientClaimAsync(claim, ct);
                throw StudioException.Conflict("studio_client_exists",
                    "The studio already has a client with your e-mail address; ask the front desk to link your account.");
            }
        }

        TryParseBirthDate(d.DateOfBirth, out var dob);
        try
        {
            var resp = await _mb.WithStaff("AddClient", token => _mb.Client.ClientApi.AddClient(
                new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientRequest
                    {
                        FirstName = claim.FirstName,
                        LastName = claim.LastName,
                        Email = claim.Email,
                        AddressLine1 = d.AddressLine1!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = d.ReferralSource!.Trim(),
                        BirthDate = new DateTimeOffset(dob, TimeSpan.Zero),
                        HomeLocation = new MindbodyPublicApi.Models.Location { Id = claim.HomeLocationId },
                    },
                }, cancellationToken: ct), ct);

            if (resp.Client?.Id is null)
            {
                await ReleaseClientClaimAsync(claim, ct);
                throw StudioException.Refused("client_not_created", "The studio did not create your client record.");
            }
            _logger.LogInformation("Studio client created for user claim");
            return await ActivateAsync(claim, resp.Client.Id, resp.Client.UniqueId ?? 0, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            // outcome unknown: settle it against the studio now; if still unknown the claim stays Pending
            var found = await TryFindClientAsync(claim);
            if (found is not null) return await ActivateAsync(claim, found.Value.Id, found.Value.UniqueId, ct);
            throw StudioException.Conflict("profile_outcome_unknown", "We could not confirm your studio profile yet; retry shortly.");
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException && ex.StatusCode == 422)
        {
            await ReleaseClientClaimAsync(claim, ct);
            throw;
        }
    }

    private async Task<(string Id, long UniqueId)?> TryFindClientAsync(StudioClient claim)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            return await FindClientByDuplicatesAsync(claim, cts.Token);
        }
        catch (StudioException)
        {
            return null;
        }
    }

    private async Task<(string Id, long UniqueId)?> FindClientByDuplicatesAsync(StudioClient claim, CancellationToken ct, bool anyone = false)
    {
        var resp = await _mb.WithStaff("GetClientDuplicates", token => _mb.Client.ClientApi.GetClientDuplicates(
            new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestEmail = claim.Email,
                RequestFirstName = claim.FirstName,
                RequestLastName = claim.LastName,
                RequestLimit = 100,
            }, cancellationToken: ct), ct);
        var hit = resp.ClientDuplicates?.FirstOrDefault(c =>
            !string.IsNullOrEmpty(c.Id) && string.Equals(c.Email, claim.Email, StringComparison.OrdinalIgnoreCase));
        return hit is null ? null : (hit.Id!, hit.UniqueId ?? 0);
    }

    private async Task<StudioClient> ActivateAsync(StudioClient claim, string id, long uniqueId, CancellationToken ct)
    {
        claim.State = StudioClient.ACTIVE;
        claim.MindbodyClientId = id;
        claim.MindbodyUniqueId = uniqueId;
        await _db.SaveChangesAsync(ct);
        return claim;
    }

    private async Task ReleaseClientClaimAsync(StudioClient claim, CancellationToken ct)
    {
        try
        {
            _db.StudioClients.Remove(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release a studio profile claim");
        }
    }

    // ============================================================== F3b class

    public async Task<StudioBookingDto> BookClassAsync(string? userName, BookClassBody body, CancellationToken ct)
    {
        if (body is null || body.ClassId <= 0) throw StudioException.BadRequest("missing_class", "'classId' is required.");
        var user = await RequireUserAsync(userName);
        var client = await EnsureClientAsync(user, body, ct);
        return await BookClassForAsync(user, client, body.ClassId, adminBooking: false, ct);
    }

    public async Task<StudioBookingDto> AdminBookClassAsync(AdminBookClassBody body, CancellationToken ct)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Shopper)) throw StudioException.BadRequest("missing_shopper", "'shopper' is required.");
        if (body.ClassId <= 0) throw StudioException.BadRequest("missing_class", "'classId' is required.");
        var user = await _users.FindByNameAsync(body.Shopper!.Trim())
                   ?? throw StudioException.NotFound("unknown_shopper", "No such shopper.");
        var client = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
        if (client is null || client.State != StudioClient.ACTIVE)
            throw StudioException.Conflict("shopper_has_no_studio_profile",
                "The shopper has no studio profile yet; they create it with their first booking.");
        return await BookClassForAsync(user, client, body.ClassId, adminBooking: true, ct);
    }

    private async Task<StudioBookingDto> BookClassForAsync(ApplicationUser user, StudioClient client, int classId,
        bool adminBooking, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = DateOnly.FromDateTime(_mb.TodayAtSite(zone));

        // the class must be one the timetable offers (re-read, never from a cache)
        var found = await FetchClasses(today, today.AddDays(LookupDays), [classId], client.MindbodyClientId, zone, ct);
        var cls = found.Items.FirstOrDefault(c => c.Id == classId);
        if (cls is null || cls.StartDateTime is null || cls.EndDateTime is null)
            throw StudioException.NotFound("unknown_class", "That class is not in the timetable.");
        if (cls.IsCanceled == true) throw StudioException.Conflict("class_cancelled", "That class has been cancelled.");
        if (!adminBooking && cls.Active != true) throw StudioException.NotFound("unknown_class", "That class is not open for booking.");
        var start = MindbodyGateway.AtSite(cls.StartDateTime.Value, zone);
        var end = MindbodyGateway.AtSite(cls.EndDateTime.Value, zone);
        var claimKey = $"{StudioBooking.KIND_CLASS}:{user.Id}:{classId}";

        var booking = await ClaimBookingAsync(claimKey, StudioBooking.KIND_CLASS, user.Id, ct, b =>
        {
            b.ClassId = classId;
            b.StartTime = start;
            b.EndTime = end;
            b.LocationId = cls.Location?.Id ?? 0;
        }, async existing => await FindVisitAsync(client, existing, ct) is { } visit ? visit : null);

        if (booking.State == StudioBooking.BOOKED) return ToDto(booking);

        if (IsFull(cls)) { await ReleaseBookingAsync(booking, ct); throw StudioException.Conflict("class_full", "That class is full."); }
        if (end <= _mb.UtcNow) { await ReleaseBookingAsync(booking, ct); throw StudioException.Conflict("class_over", "That class is over."); }

        try
        {
            var resp = await _mb.WithStaff("AddClientToClass", token => _mb.Client.ClassApi.AddClientToClass(
                new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = client.MindbodyClientId, ClassId = classId },
                }, cancellationToken: ct), ct);
            var visit = resp.Visit;
            if (visit?.WaitlistEntryId is not null || visit?.Id is null)
            {
                // we asked for a place, not a waitlist spot
                await ReleaseBookingAsync(booking, ct);
                throw StudioException.Conflict("class_full", "That class is full.");
            }
            return await CompleteBookingAsync(booking, visit.Id.Value, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            var visitId = await TrySettleAsync(() => FindVisitAsync(client, booking, ct));
            if (visitId.HasValue) return await CompleteBookingAsync(booking, visitId.Value, ct);
            throw StudioException.Conflict("booking_outcome_unknown", "We could not confirm that booking yet; try again shortly.");
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException)
        {
            if (ex.StatusCode != 409 || ex.Code != "class_full") await ReleaseBookingAsync(booking, ct);
            throw;
        }
    }

    private async Task<long?> FindVisitAsync(StudioClient client, StudioBooking b, CancellationToken ct)
    {
        var resp = await _mb.WithStaff("GetClientSchedule", token => _mb.Client.ClientApi.GetClientSchedule(
            new MindbodyPublicApi.Requests.ClientApi.GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = client.MindbodyClientId,
                RequestStartDate = new DateTimeOffset(b.StartTime.Date.AddDays(-1), b.StartTime.Offset),
                RequestEndDate = new DateTimeOffset(b.StartTime.Date.AddDays(2).AddSeconds(-1), b.StartTime.Offset),
                RequestLimit = 200,
            }, cancellationToken: ct), ct);
        var page = resp.PaginationResponse;
        var visit = resp.Visits?.FirstOrDefault(v => v.ClassId == b.ClassId && v.LateCancelled != true && v.Id.HasValue);
        if (visit is null && page?.TotalResults > (resp.Visits?.Count ?? 0))
            throw new StudioUnknownOutcomeException("The studio's schedule could not be read completely.");
        return visit?.Id;
    }

    // ======================================================== F3c appointment

    public async Task<StudioBookingDto> BookAppointmentAsync(string? userName, BookAppointmentBody body, CancellationToken ct)
    {
        if (body is null || body.SessionTypeId <= 0) throw StudioException.BadRequest("missing_session_type", "'sessionTypeId' is required.");
        if (body.StartTime is null) throw StudioException.BadRequest("missing_start_time", "'startTime' is required.");
        var user = await RequireUserAsync(userName);

        var types = await _mb.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == body.SessionTypeId);
        if (type is null || type.Type is null || !type.Type.Is("Appointment"))
            throw StudioException.NotFound("unknown_session_type", "That is not a session type the studio offers.");
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var zone = await _mb.GetSiteZoneAsync(ct);
        var requested = TimeZoneInfo.ConvertTime(body.StartTime.Value, zone);
        var start = MindbodyGateway.AtSite(requested.DateTime, zone);
        if (start <= _mb.UtcNow) throw StudioException.BadRequest("time_in_past", "That time has already passed.");

        // the time must be one the studio has a trainer free for (never trusted from the caller)
        var day = DateOnly.FromDateTime(requested.DateTime);
        var items = await _mb.Walk<Availability>(async (limit, offset) =>
        {
            var resp = await _mb.WithStaff("GetBookableItems", token => _mb.Client.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = [body.SessionTypeId],
                    // one whole site-day, expressed with the site's own offset
                    RequestStartDate = MindbodyGateway.AtSite(day.ToDateTime(TimeOnly.MinValue), zone),
                    RequestEndDate = MindbodyGateway.AtSite(day.ToDateTime(new TimeOnly(23, 59, 59)), zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (resp.Availabilities, resp.PaginationResponse);
        });

        var match = items.Items.FirstOrDefault(a =>
            a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null &&
            a.StartDateTime.Value.DateTime <= requested.DateTime &&
            requested.DateTime <= (a.BookableEndDateTime ?? a.StartDateTime).Value.DateTime);
        if (match is null)
        {
            if (!items.IsComplete) throw StudioException.Unavailable("The studio's availability could not be read completely.");
            throw StudioException.NotFound("time_not_available", "No trainer is free to start a session of that type then.");
        }

        var client = await EnsureClientAsync(user, body, ct);
        var claimKey = $"{StudioBooking.KIND_APPOINTMENT}:{user.Id}:{body.SessionTypeId}:{start.UtcTicks}";
        var booking = await ClaimBookingAsync(claimKey, StudioBooking.KIND_APPOINTMENT, user.Id, ct, b =>
        {
            b.SessionTypeId = body.SessionTypeId;
            b.StaffId = match.Staff!.Id!.Value;
            b.LocationId = match.Location!.Id!.Value;
            b.StartTime = start;
            b.EndTime = start.AddMinutes(minutes);
        }, async existing => await FindAppointmentAsync(client, existing, ct) is { } id ? id : null);

        if (booking.State == StudioBooking.BOOKED) return ToDto(booking);
        var reference = booking.BookingId.ToString("N");

        try
        {
            var resp = await _mb.WithStaff("AddAppointment", token => _mb.Client.AppointmentApi.AddAppointment(
                new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = client.MindbodyClientId,
                        LocationId = booking.LocationId,
                        SessionTypeId = booking.SessionTypeId,
                        StaffId = booking.StaffId,
                        StartDateTime = start,
                        EndDateTime = booking.EndTime,
                        PartnerExternalId = reference,
                    },
                }, cancellationToken: ct), ct);
            var id = resp.Appointment?.Id;
            if (id is null) { await ReleaseBookingAsync(booking, ct); throw StudioException.Refused("not_booked", "The studio did not book that session."); }
            return await CompleteBookingAsync(booking, id.Value, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            var id = await TrySettleAsync(() => FindAppointmentAsync(client, booking, ct));
            if (id.HasValue) return await CompleteBookingAsync(booking, id.Value, ct);
            throw StudioException.Conflict("booking_outcome_unknown", "We could not confirm that booking yet; try again shortly.");
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException)
        {
            await ReleaseBookingAsync(booking, ct);
            throw;
        }
    }

    private async Task<long?> FindAppointmentAsync(StudioClient client, StudioBooking b, CancellationToken ct)
    {
        var reference = b.BookingId.ToString("N");
        var resp = await _mb.WithStaff("GetStaffAppointments", token => _mb.Client.AppointmentApi.GetStaffAppointments(
            new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = client.MindbodyClientId,
                RequestStartDate = new DateTimeOffset(b.StartTime.Date.AddDays(-1), b.StartTime.Offset),
                RequestEndDate = new DateTimeOffset(b.StartTime.Date.AddDays(2).AddSeconds(-1), b.StartTime.Offset),
                RequestLimit = 200,
            }, cancellationToken: ct), ct);
        if (resp.PaginationResponse?.TotalResults > (resp.Appointments?.Count ?? 0))
            throw new StudioUnknownOutcomeException("The studio's appointment list could not be read completely.");
        var hit = resp.Appointments?.FirstOrDefault(a =>
            a.Id.HasValue && string.Equals(a.PartnerExternalId, reference, StringComparison.OrdinalIgnoreCase)
            && !(a.Status?.ToString() ?? "").Contains("Cancel", StringComparison.OrdinalIgnoreCase));
        return hit?.Id;
    }

    // ================================================================ F4 cancel

    public Task<StudioCancelDto> CancelClassBookingAsync(string? userName, Guid bookingId, CancellationToken ct)
        => CancelAsync(userName, bookingId, StudioBooking.KIND_CLASS, ct);

    public Task<StudioCancelDto> CancelAppointmentBookingAsync(string? userName, Guid bookingId, CancellationToken ct)
        => CancelAsync(userName, bookingId, StudioBooking.KIND_APPOINTMENT, ct);

    private async Task<StudioCancelDto> CancelAsync(string? userName, Guid bookingId, string kind, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        // only the caller's own booking made through this application; never reveals anyone else's
        var b = await _db.StudioBookings.FirstOrDefaultAsync(x => x.BookingId == bookingId && x.Kind == kind && x.UserId == user.Id, ct);
        if (b is null || b.State == StudioBooking.PENDING)
            throw StudioException.NotFound("unknown_booking", "You have no such booking.");
        if (b.State == StudioBooking.CANCELLED) return new StudioCancelDto(b.BookingId, "Cancelled");

        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct)
                     ?? throw StudioException.NotFound("unknown_booking", "You have no such booking.");

        if (b.State == StudioBooking.CANCELLING)
        {
            if (_mb.UtcNow - b.UpdatedAt < PendingGrace)
                throw StudioException.Conflict("cancel_in_progress", "That cancellation is already being processed.");
            // an earlier attempt never finished: see what the studio holds now
            var still = kind == StudioBooking.KIND_CLASS
                ? await FindVisitAsync(client, b, ct)
                : await FindAppointmentAsync(client, b, ct);
            if (still is null) return await FinishCancelAsync(b, ct);
            b.UpdatedAt = _mb.UtcNow;
            await _db.SaveChangesAsync(ct); // concurrency-checked take-over
        }
        else
        {
            // claim the cancel: only one caller moves Booked -> Cancelling
            b.State = StudioBooking.CANCELLING;
            b.UpdatedAt = _mb.UtcNow;
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                await _db.Entry(b).ReloadAsync(ct);
                if (b.State == StudioBooking.CANCELLED) return new StudioCancelDto(b.BookingId, "Cancelled");
                throw StudioException.Conflict("cancel_in_progress", "That cancellation is already being processed.");
            }
        }

        try
        {
            if (kind == StudioBooking.KIND_CLASS)
            {
                await _mb.WithStaff("RemoveClientFromClass", token => _mb.Client.ClassApi.RemoveClientFromClass(
                    new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = b.ClassId,
                            ClientId = client.MindbodyClientId,
                            VisitId = checked((int)b.MindbodyId),
                        },
                    }, cancellationToken: ct), ct);
            }
            else
            {
                await _mb.WithStaff("UpdateAppointment", token => _mb.Client.AppointmentApi.UpdateAppointment(
                    new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = b.MindbodyId, Execute = "cancel" },
                    }, cancellationToken: ct), ct);
            }
            return await FinishCancelAsync(b, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            var still = await TrySettleAsync(() => kind == StudioBooking.KIND_CLASS
                ? FindVisitAsync(client, b, ct) : FindAppointmentAsync(client, b, ct), settled: true);
            if (still.Settled && still.Value is null) return await FinishCancelAsync(b, ct);
            throw StudioException.Conflict("cancel_outcome_unknown", "We could not confirm that cancellation yet; try again shortly.");
        }
        catch (StudioException)
        {
            // refused (e.g. too late to cancel): the booking stands
            b.State = StudioBooking.BOOKED;
            b.UpdatedAt = _mb.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<StudioCancelDto> FinishCancelAsync(StudioBooking b, CancellationToken ct)
    {
        b.State = StudioBooking.CANCELLED;
        b.UpdatedAt = _mb.UtcNow;
        await _db.SaveChangesAsync(ct);
        _mb.Evict("studio:classes");
        return new StudioCancelDto(b.BookingId, "Cancelled");
    }

    // ============================================================ booking claims

    /// <summary>
    /// Claims the booking in our own store BEFORE the studio is called. The primary key refuses a second
    /// claim, so a retried or concurrent request never reaches the studio twice.
    /// Returns the claimed row, or an already-Booked row for a repeat of a request that succeeded.
    /// </summary>
    private async Task<StudioBooking> ClaimBookingAsync(string claimKey, string kind, string userId, CancellationToken ct,
        Action<StudioBooking> fill, Func<StudioBooking, Task<long?>> settle)
    {
        var fresh = new StudioBooking { ClaimKey = claimKey, Kind = kind, UserId = userId, State = StudioBooking.PENDING };
        fill(fresh);
        _db.StudioBookings.Add(fresh);
        try
        {
            await _db.SaveChangesAsync(ct);
            return fresh;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(fresh).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookings.FirstAsync(b => b.ClaimKey == claimKey, ct);
        switch (existing.State)
        {
            case StudioBooking.BOOKED:
                return existing;
            case StudioBooking.CANCELLED:
                // booking the same thing again after cancelling it
                fill(existing);
                existing.State = StudioBooking.PENDING;
                existing.BookingId = Guid.NewGuid();
                existing.MindbodyId = 0;
                existing.CreatedAt = existing.UpdatedAt = _mb.UtcNow;
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException)
                {
                    throw StudioException.Conflict("booking_in_progress", "That booking is already being processed.");
                }
                return existing;
            default: // Pending (or Cancelling)
                if (existing.State == StudioBooking.CANCELLING)
                    throw StudioException.Conflict("cancel_in_progress", "That booking is being cancelled.");
                if (_mb.UtcNow - existing.CreatedAt < PendingGrace)
                    throw StudioException.Conflict("booking_in_progress", "That booking is already being processed.");
                // an earlier attempt never finished: did the studio book it?
                var found = await settle(existing);
                if (found.HasValue) { return await CompleteBookingAsync(existing, found.Value, ct, saveOnly: true); }
                existing.CreatedAt = _mb.UtcNow; // take over the stale claim
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException)
                {
                    throw StudioException.Conflict("booking_in_progress", "That booking is already being processed.");
                }
                return existing;
        }
    }

    private async Task<StudioBookingDto> CompleteBookingAsync(StudioBooking b, long mindbodyId, CancellationToken ct)
    {
        await CompleteBookingAsync(b, mindbodyId, ct, saveOnly: true);
        _mb.Evict("studio:classes");
        return ToDto(b);
    }

    private async Task<StudioBooking> CompleteBookingAsync(StudioBooking b, long mindbodyId, CancellationToken ct, bool saveOnly)
    {
        b.State = StudioBooking.BOOKED;
        b.MindbodyId = mindbodyId;
        b.UpdatedAt = _mb.UtcNow;
        await _db.SaveChangesAsync(ct);
        return b;
    }

    private async Task ReleaseBookingAsync(StudioBooking b, CancellationToken ct)
    {
        try
        {
            _db.StudioBookings.Remove(b);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release a booking claim");
        }
    }

    private static StudioBookingDto ToDto(StudioBooking b)
        => new(b.BookingId, b.Kind, b.StartTime, b.EndTime,
            b.Kind == StudioBooking.KIND_CLASS ? b.ClassId : null,
            b.Kind == StudioBooking.KIND_APPOINTMENT ? b.SessionTypeId : null);

    /// <summary>A short, bounded re-read to settle an unknown outcome; null when it cannot be settled.</summary>
    private async Task<long?> TrySettleAsync(Func<Task<long?>> read)
    {
        try { return await read().WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (Exception ex) when (ex is StudioException or TimeoutException) { return null; }
    }

    private async Task<(bool Settled, long? Value)> TrySettleAsync(Func<Task<long?>> read, bool settled)
    {
        try { return (true, await read().WaitAsync(TimeSpan.FromSeconds(8))); }
        catch (Exception ex) when (ex is StudioException or TimeoutException) { return (false, null); }
    }
}
