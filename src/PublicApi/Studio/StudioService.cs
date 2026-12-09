using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio bookings on top of Mindbody. Every public method is bounded by one request deadline; every write
/// follows claim (our database) -> Mindbody call -> record, and a write whose outcome is unknown is settled
/// by re-reading Mindbody before the method returns.
/// </summary>
public class StudioService
{
    /// <summary>The most a caller waits for one request, all Mindbody calls included.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WaitForOther = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private const int MaxRangeDays = 31;
    private const int ClassLookupDays = 92;

    private readonly MindbodyGateway _gw;
    private readonly StudioReference _ref;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;
    private readonly TimeProvider _clock = TimeProvider.System;

    public StudioService(MindbodyGateway gateway, StudioReference reference, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _ref = reference;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "studio_timeout", "The studio system did not answer in time.");
        }
    }

    /// <summary>
    /// The store refusing a second claim for the same key: a DbUpdateException on a relational database, a raw
    /// ArgumentException on the in-memory provider.
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static StudioException Bad(string reason, string message) => new(400, reason, $"{reason}: {message}");
    private static StudioException Refuse(int status, string reason, string message) => new(status, reason, $"{reason}: {message}");

    // =================================================================== 1. classes

    public Task<StudioClassListDto> ListClassesAsync(string userName, DateOnly? from, DateOnly? to, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var zone = await _ref.GetZoneAsync(ct);
            var today = StudioReference.Today(zone, _clock);
            var start = from ?? today;
            var end = to ?? start.AddDays(7);
            ValidateRange(start, end);

            var user = await FindUserAsync(userName);
            var studioClient = user is null ? null : await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id && c.State == StudioClient.Active, ct);

            var (classes, complete) = await _gw.ReadAllAsync<Class>(async (token, offset, limit, c) =>
            {
                var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestStartDateTime = StudioReference.DayParam(zone, start),
                    RequestEndDateTime = StudioReference.DayParam(zone, end),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestClientId = studioClient?.MindbodyClientId,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, null, c);
                return (r.Classes, r.PaginationResponse?.TotalResults);
            }, ct);

            var now = _clock.GetUtcNow();
            var shown = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
            foreach (var cl in classes)
            {
                if (!IsAttendable(cl) || cl.Id is null || cl.StartDateTime is null || cl.EndDateTime is null) continue;
                var s = StudioReference.FromSiteWall(zone, cl.StartDateTime.Value);
                var e = StudioReference.FromSiteWall(zone, cl.EndDateTime.Value);
                var day = DateOnly.FromDateTime(s.DateTime);
                if (s <= now || day < start || day > end) continue;
                shown.Add((s, new StudioClassDto(cl.Id.Value, cl.ClassDescription?.Name,
                    StudioReference.Format(s), StudioReference.Format(e), cl.Location?.Id, cl.Location?.Name,
                    cl.Staff?.DisplayName ?? cl.Staff?.Name, SpotsLeft(cl))));
            }
            var ordered = shown.OrderBy(x => x.Start).Select(x => x.Dto).ToList();
            string? nextFrom = null;
            if (!complete && classes.Count > 0)
            {
                var last = classes.Where(x => x.StartDateTime is not null).Select(x => DateOnly.FromDateTime(x.StartDateTime!.Value.DateTime)).DefaultIfEmpty(start).Max();
                nextFrom = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            return new StudioClassListDto(start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ordered, complete, nextFrom);
        }, requestAborted);

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw Bad("invalid_range", "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxRangeDays) throw Bad("range_too_long", $"The range can cover at most {MaxRangeDays} days.");
    }

    /// <summary>A class a shopper can attend: scheduled, not cancelled, still open for booking, with a place left.</summary>
    private static bool IsAttendable(Class c) =>
        c.IsCanceled != true && c.Active != false && c.IsAvailable != false && SpotsLeft(c) is null or > 0;

    private static int? SpotsLeft(Class c)
    {
        if (c.WebCapacity is > 0) return Math.Max(0, c.WebCapacity.Value - (c.WebBooked ?? 0));
        if (c.MaxCapacity is not null) return Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0));
        return null;
    }

    // =================================================================== 2. session times

    public Task<StudioSlotListDto> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            if (sessionTypeId is null) throw Bad("session_type_required", "sessionTypeId is required.");
            if (from is null || to is null) throw Bad("range_required", "'from' and 'to' dates are required.");
            ValidateRange(from.Value, to.Value);

            var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is null or <= 0) throw Refuse(502, "session_length_unknown", "The studio did not report how long this session lasts.");
            var zone = await _ref.GetZoneAsync(ct);

            var r = await _gw.ReadAsync((token, ro, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
            }, ro, c), ct);

            var times = (r.SessionTypeActiveSessionTimes ?? Array.Empty<MindbodyPublicApi.Models.SessionTypeActiveSessionTimes>())
                .Where(x => x.SessionTypeId == sessionTypeId)
                .SelectMany(x => x.ActiveSessionTimes ?? Array.Empty<string>())
                .Select(ParseTimeOfDay).Distinct().OrderBy(t => t).ToList();

            var now = _clock.GetUtcNow();
            var slots = new List<StudioSlotDto>();
            for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
            {
                foreach (var t in times)
                {
                    var wall = day.ToDateTime(t);
                    if (zone.IsInvalidTime(wall)) continue; // the clock never shows this time on this day
                    var start = StudioReference.FromWall(zone, wall);
                    if (start <= now) continue;
                    var end = start.AddMinutes(length.Value);
                    slots.Add(new StudioSlotDto(StudioReference.Format(start), StudioReference.Format(end)));
                }
            }
            return new StudioSlotListDto(sessionTypeId.Value, from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                to.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), slots);
        }, requestAborted);

    private static TimeOnly ParseTimeOfDay(string raw)
    {
        if (TimeOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return TimeOnly.FromDateTime(d);
        throw Refuse(502, "studio_unavailable", "The studio sent a session time the app could not read.");
    }

    private async Task<SessionType> RequireAppointmentTypeAsync(int id, CancellationToken ct)
    {
        var types = await _ref.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == id && StudioReference.IsAppointmentType(t));
        return type ?? throw Refuse(404, "session_type_not_found", "The studio does not offer that session type for online booking.");
    }

    // =================================================================== client identity

    private async Task<ApplicationUser> RequireUserAsync(string userName)
    {
        var user = await FindUserAsync(userName);
        return user ?? throw Refuse(401, "unknown_user", "The signed-in user does not exist.");
    }

    private Task<ApplicationUser?> FindUserAsync(string? userName) =>
        string.IsNullOrWhiteSpace(userName) ? Task.FromResult<ApplicationUser?>(null) : _users.FindByNameAsync(userName);

    private static readonly Dictionary<string, string> RequiredFieldAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FirstName"] = "firstName", ["LastName"] = "lastName", ["Email"] = "email",
        ["AddressLine1"] = "addressLine1", ["Address"] = "addressLine1", ["Address1"] = "addressLine1",
        ["City"] = "city", ["State"] = "state", ["PostalCode"] = "postalCode", ["Zip"] = "postalCode",
        ["BirthDate"] = "birthDate", ["Birthdate"] = "birthDate", ["DateOfBirth"] = "birthDate",
        ["MobilePhone"] = "mobilePhone", ["Phone"] = "mobilePhone",
        ["ReferredBy"] = "referralSource", ["ReferralSource"] = "referralSource",
        ["HomeLocation"] = "homeLocationId",
    };

    private async Task<List<string>> MissingDetailsAsync(StudioClientDetails? d, string? email, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var have = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["firstName"] = !string.IsNullOrWhiteSpace(d.FirstName),
            ["lastName"] = !string.IsNullOrWhiteSpace(d.LastName),
            ["email"] = !string.IsNullOrWhiteSpace(email),
            ["homeLocationId"] = d.HomeLocationId is not null,
            ["addressLine1"] = !string.IsNullOrWhiteSpace(d.AddressLine1),
            ["city"] = !string.IsNullOrWhiteSpace(d.City),
            ["state"] = !string.IsNullOrWhiteSpace(d.State),
            ["postalCode"] = !string.IsNullOrWhiteSpace(d.PostalCode),
            ["birthDate"] = d.BirthDate is not null,
            ["mobilePhone"] = !string.IsNullOrWhiteSpace(d.MobilePhone),
            ["referralSource"] = !string.IsNullOrWhiteSpace(d.ReferralSource),
        };
        var missing = have.Where(kv => !kv.Value).Select(kv => kv.Key).ToList();
        // Whatever else the studio's own settings insist on.
        foreach (var required in await _ref.GetRequiredClientFieldsAsync(ct))
        {
            if (RequiredFieldAliases.TryGetValue(required, out var ours))
            {
                if (have[ours] == false && !missing.Contains(ours)) missing.Add(ours);
            }
            else
            {
                throw Refuse(422, "studio_requires_unsupported_field",
                    $"The studio requires a client field ('{required}') this app cannot collect. The studio must change its client settings.");
            }
        }
        return missing;
    }

    /// <summary>
    /// Returns the Mindbody client id of the signed-in shopper, creating the client once (first booking only,
    /// at the home location given then). The claim is the <c>StudioClients</c> primary key: a second request
    /// is refused by the database before it can reach Mindbody.
    /// </summary>
    private async Task<(string ClientId, ApplicationUser User)> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
        if (existing is { State: StudioClient.Active, MindbodyClientId: not null }) return (existing.MindbodyClientId, user);

        if (string.IsNullOrWhiteSpace(user.Email))
            throw Refuse(422, "email_required", "Your account has no email address, which the studio needs to create your client record.");

        var missing = await MissingDetailsAsync(details, user.Email, ct);
        if (missing.Count > 0)
            throw Refuse(400, "client_details_required", "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (details!.BirthDate!.Value > DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime))
            throw Bad("invalid_birth_date", "birthDate must be in the past.");
        var locations = await _ref.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == details.HomeLocationId))
            throw Refuse(422, "location_not_found", "That home location is not one of the studio's locations.");
        var referrals = await _ref.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, details.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw Refuse(422, "referral_source_invalid", "referralSource must be one of: " + string.Join(", ", referrals) + ".");

        // --- claim (database), before Mindbody is called
        var claim = new StudioClient
        {
            UserId = user.Id, State = StudioClient.Creating, HomeLocationId = details.HomeLocationId!.Value,
            ClaimedAtUtc = _clock.GetUtcNow().UtcDateTime,
        };
        var settling = false;
        try
        {
            _db.StudioClients.Add(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var other = await WaitForClientAsync(user.Id, ct);
            if (other.State == StudioClient.Active && other.MindbodyClientId is not null) return (other.MindbodyClientId, user);
            // A claim that never finished (the process died or the outcome was unknown): take it over and
            // settle it by looking the client up before creating anything.
            var tracked = await _db.StudioClients.FirstAsync(c => c.UserId == user.Id, ct);
            try
            {
                tracked.ClaimedAtUtc = _clock.GetUtcNow().UtcDateTime;
                tracked.HomeLocationId = details.HomeLocationId!.Value;
                tracked.Version = Guid.NewGuid();
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(tracked).State = EntityState.Detached;
                var again = await WaitForClientAsync(user.Id, ct);
                if (again.State == StudioClient.Active && again.MindbodyClientId is not null) return (again.MindbodyClientId, user);
                throw Refuse(409, "client_creation_in_progress", "Your studio profile is being created. Try again in a moment.");
            }
            claim = tracked;
            settling = true;
        }

        try
        {
            var firstName = details.FirstName!.Trim();
            var lastName = details.LastName!.Trim();
            var found = await FindClientByEmailAsync(user.Email, firstName, lastName, ct);
            string? clientId = null;
            if (found is not null)
            {
                if (!settling && !user.EmailConfirmed)
                    throw Refuse(409, "studio_client_exists", "A studio client with this email already exists. Please contact the studio.");
                clientId = found.Id;
            }
            else
            {
                clientId = await CreateClientAsync(user, details, firstName, lastName, referral, ct);
            }
            claim.MindbodyClientId = clientId;
            claim.State = StudioClient.Active;
            claim.Version = Guid.NewGuid();
            await _db.SaveChangesAsync(CancellationToken.None);
            return (clientId!, user);
        }
        catch (UnknownOutcomeException)
        {
            // Leave the claim in "Creating": the next request settles it by lookup before creating anything.
            throw Refuse(503, "outcome_unknown", "The studio system did not confirm your profile. Please try again.");
        }
        catch
        {
            // A definite refusal: release the claim so the shopper can try again with corrected details.
            await ReleaseClientClaimAsync(claim);
            throw;
        }
    }

    private async Task ReleaseClientClaimAsync(StudioClient claim)
    {
        try
        {
            _db.StudioClients.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the studio client claim for {UserId}", claim.UserId);
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    /// <summary>Waits (bounded) for another request that holds the claim; returns the row as it then stands.</summary>
    private async Task<StudioClient> WaitForClientAsync(string userId, CancellationToken ct)
    {
        var deadline = _clock.GetUtcNow() + WaitForOther;
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, ct);
            if (row is null) throw Refuse(409, "client_creation_in_progress", "Your studio profile is being created. Try again in a moment.");
            if (row.State == StudioClient.Active) return row;
            var age = _clock.GetUtcNow().UtcDateTime - row.ClaimedAtUtc;
            if (age > StaleClaim || _clock.GetUtcNow() >= deadline)
            {
                if (age > StaleClaim) return row; // stale: the caller takes it over
                throw Refuse(409, "client_creation_in_progress", "Your studio profile is being created. Try again in a moment.");
            }
            await Task.Delay(250, ct);
        }
    }

    private async Task<ClientWithSuspensionInfo?> FindClientByEmailAsync(string email, string firstName, string lastName, CancellationToken ct)
    {
        var (clients, complete) = await _gw.ReadAllAsync<ClientWithSuspensionInfo>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestSearchText = email, RequestIncludeInactive = true,
                RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, ct);
        var match = clients.FirstOrDefault(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.FirstName?.Trim(), firstName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.LastName?.Trim(), lastName, StringComparison.OrdinalIgnoreCase));
        if (match is null) StudioReference.RequireComplete(complete); // an incomplete read must not look like "not found"
        return match;
    }

    private async Task<string> CreateClientAsync(ApplicationUser user, StudioClientDetails d, string firstName, string lastName, string referral, CancellationToken ct)
    {
        try
        {
            var response = await _gw.WriteAsync((token, ro, c) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = user.Email,
                    AddressLine1 = d.AddressLine1!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(d.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = referral,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                },
            }, ro, c), ct);
            if (string.IsNullOrEmpty(response.Client?.Id))
                throw new UnknownOutcomeException("AddClient answered without a client id.", null);
            return response.Client!.Id!;
        }
        catch (UnknownOutcomeException)
        {
            // Settle by looking the client up (same email and name); the connection may have failed after it was created.
            using var settle = new CancellationTokenSource(SettleBudget);
            try
            {
                var found = await FindClientByEmailAsync(user.Email!, firstName, lastName, settle.Token);
                if (found?.Id is not null) return found.Id;
            }
            catch (Exception settleEx) when (settleEx is StudioException or OperationCanceledException)
            {
                _logger.LogWarning(settleEx, "Could not settle an unknown AddClient outcome");
                throw;
            }
            throw Refuse(502, "studio_unavailable", "The studio system did not create your profile. Please try again.");
        }
        catch (MindbodyRefusalException ex)
        {
            throw ex.Code switch
            {
                "ClientAlreadyExists" or "DuplicateClient" => Refuse(409, "studio_client_exists", "A studio client with these details already exists. Please contact the studio."),
                _ => Refuse(422, "client_refused", $"The studio would not create your profile ({ex.Code ?? "refused"})."),
            };
        }
    }

    // =================================================================== class booking

    public Task<StudioBookingDto> BookClassAsync(string userName, int? classId, StudioClientDetails? details, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            if (classId is null or <= 0) throw Bad("class_required", "classId is required.");
            var zone = await _ref.GetZoneAsync(ct);
            var cl = await FindClassAsync(classId.Value, zone, ct);
            if (!IsBookableByShopper(cl, zone)) throw Refuse(409, "class_not_bookable", "That class is cancelled, full, closed for booking or already started.");
            var (clientId, user) = await EnsureClientAsync(userName, details, ct);
            return await BookClassForAsync(user.Id, clientId, cl, zone, ct);
        }, requestAborted);

    public Task<StudioBookingDto> BookClassForShopperAsync(string? shopper, int? classId, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            if (string.IsNullOrWhiteSpace(shopper)) throw Bad("shopper_required", "shopper is required.");
            if (classId is null or <= 0) throw Bad("class_required", "classId is required.");
            var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
            if (user is null) throw Refuse(404, "shopper_not_found", "No shopper with that user name or email.");
            var studioClient = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id && c.State == StudioClient.Active, ct);
            if (studioClient?.MindbodyClientId is null)
                throw Refuse(422, "shopper_has_no_studio_client", "That shopper has not made a first booking yet, so has no studio client. They must book once themselves.");
            var zone = await _ref.GetZoneAsync(ct);
            var cl = await FindClassAsync(classId.Value, zone, ct);
            if (cl.IsCanceled == true || cl.Active == false)
                throw Refuse(409, "class_not_bookable", "That class is cancelled.");
            return await BookClassForAsync(user.Id, studioClient.MindbodyClientId, cl, zone, ct);
        }, requestAborted);

    private bool IsBookableByShopper(Class c, TimeZoneInfo zone) =>
        IsAttendable(c) && c.StartDateTime is not null && StudioReference.FromSiteWall(zone, c.StartDateTime.Value) > _clock.GetUtcNow();

    /// <summary>The class with this id, from the studio's timetable (a lookup by id needs a date window).</summary>
    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioReference.Today(zone, _clock);
        var (classes, complete) = await _gw.ReadAllAsync<Class>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClassIds = new[] { classId },
                RequestStartDateTime = StudioReference.DayParam(zone, today.AddDays(-1)),
                RequestEndDateTime = StudioReference.DayParam(zone, today.AddDays(ClassLookupDays)),
                RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);
        var found = classes.FirstOrDefault(c => c.Id == classId);
        if (found is null)
        {
            StudioReference.RequireComplete(complete);
            throw Refuse(404, "class_not_found", "No such class in the studio's timetable.");
        }
        return found;
    }

    private async Task<StudioBookingDto> BookClassForAsync(string userId, string clientId, Class cl, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cl.Id!.Value;
        var start = StudioReference.FromSiteWall(zone, cl.StartDateTime!.Value);
        var end = StudioReference.FromSiteWall(zone, cl.EndDateTime ?? cl.StartDateTime.Value);

        var row = await ClaimBookingAsync(userId, StudioBooking.KindClass, classId.ToString(CultureInfo.InvariantCulture), clientId, ct);
        if (row.Done is not null) return ToDto(row.Done, zone);
        var claim = row.Claim!;
        claim.ClassId = classId;
        claim.StartUtc = start.UtcDateTime;
        claim.EndUtc = end.UtcDateTime;

        try
        {
            // Already in the class (booked at the desk, or by an earlier request whose answer was lost)?
            var visit = await FindClassVisitAsync(clientId, classId, start, zone, ct);
            if (visit?.Id is not null)
            {
                return await RecordBookedAsync(claim, visit.Id.Value, zone);
            }
            if (SpotsLeft(cl) is <= 0)
                throw Refuse(409, "class_full", "That class is full.");

            var response = await _gw.WriteAsync((token, ro, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId, ClassId = classId, BookAsDropIn = true, SendEmail = false,
                },
            }, ro, c), ct);

            if (response.Visit?.WaitlistEntryId is not null)
                throw Refuse(409, "class_full", "That class is full.");
            if (response.Visit?.Id is null)
                throw new UnknownOutcomeException("AddClientToClass answered without a visit id.", null);
            return await RecordBookedAsync(claim, response.Visit.Id.Value, zone);
        }
        catch (UnknownOutcomeException)
        {
            // The write may have landed: settle by reading the client's visits for that class.
            return await SettleClassBookingAsync(claim, clientId, classId, start, zone);
        }
        catch (MindbodyRefusalException ex)
        {
            await ReleaseClaimAsync(claim);
            throw MapBookingRefusal(ex);
        }
        catch (StudioException)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    private async Task<StudioBookingDto> SettleClassBookingAsync(StudioBooking claim, string clientId, int classId, DateTimeOffset start, TimeZoneInfo zone)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        Visit? visit;
        try
        {
            visit = await FindClassVisitAsync(clientId, classId, start, zone, settle.Token);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            // The re-read failed too: keep the claim so the next request settles it before sending anything.
            throw Refuse(503, "outcome_unknown", "The studio system did not confirm the booking. Please try again.");
        }
        if (visit?.Id is not null) return await RecordBookedAsync(claim, visit.Id.Value, zone);
        await ReleaseClaimAsync(claim);
        throw Refuse(502, "studio_unavailable", "The studio system did not confirm the booking. Nothing was booked; please try again.");
    }

    private static StudioException MapBookingRefusal(MindbodyRefusalException ex) => ex.Code switch
    {
        "ClassRequiresPayment" => Refuse(422, "payment_required", "This class needs a payment or pass the studio has not recorded for you."),
        "ClassFull" or "ClassCapacityReached" => Refuse(409, "class_full", "That class is full."),
        "AlreadyBooked" or "ClientAlreadyBooked" or "ClientAlreadyEnrolled" => Refuse(409, "already_booked", "You are already booked."),
        "DoubleBooking" or "AppointmentDoubleBooked" or "ClientDoubleBooked" => Refuse(409, "double_booked", "You already have a booking at that time."),
        "ClassNotFound" or "InvalidClassId" => Refuse(404, "class_not_found", "No such class in the studio's timetable."),
        _ => Refuse(422, "booking_refused", $"The studio would not take that booking ({ex.Code ?? "refused"})."),
    };

    private async Task<Visit?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classStart, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(classStart.DateTime);
        var (visits, complete) = await _gw.ReadAllAsync<Visit>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = StudioReference.DayParam(zone, day), RequestEndDate = StudioReference.DayParam(zone, day),
                RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        var hit = visits.FirstOrDefault(v => v.ClassId == classId && !IsCancelledVisit(v));
        if (hit is null) StudioReference.RequireComplete(complete);
        return hit;
    }

    private static bool IsCancelledVisit(Visit v) =>
        v.LateCancelled == true || (v.AppointmentStatus is not null &&
            (v.AppointmentStatus.Is("Cancelled") || v.AppointmentStatus.Is("LateCancelled")));

    // =================================================================== appointment booking

    public Task<StudioBookingDto> BookAppointmentAsync(string userName, int? sessionTypeId, int? locationId, DateTimeOffset? startTime,
        StudioClientDetails? details, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            if (sessionTypeId is null) throw Bad("session_type_required", "sessionTypeId is required.");
            if (locationId is null) throw Bad("location_required", "locationId is required.");
            if (startTime is null) throw Bad("start_time_required", "startTime is required (ISO-8601 with UTC offset).");

            var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is null or <= 0) throw Refuse(502, "session_length_unknown", "The studio did not report how long this session lasts.");
            var locations = await _ref.GetLocationsAsync(ct);
            if (!locations.Any(l => l.Id == locationId)) throw Refuse(404, "location_not_found", "That location is not one of the studio's locations.");
            var zone = await _ref.GetZoneAsync(ct);

            var start = TimeZoneInfo.ConvertTime(startTime.Value, zone);
            if (start <= _clock.GetUtcNow()) throw Refuse(409, "slot_in_the_past", "That time has already passed.");
            var end = start.AddMinutes(length.Value);

            // The start must be a time the studio offers a session at, with a trainer free then.
            var availability = await FindAvailabilityAsync(sessionTypeId.Value, locationId.Value, start, zone, type.ResourceRequired == true, ct);
            if (availability is null) throw Refuse(409, "slot_not_available", "No trainer is free for that session at that time.");
            var staffId = availability.Staff?.Id ?? throw Refuse(502, "studio_unavailable", "The studio did not say which trainer is free.");
            var resourceIds = type.ResourceRequired == true
                ? availability.ResourceAvailabilities?.Select(r => r.ResourceId).Where(i => i is not null).Select(i => i!.Value).Take(1).ToList()
                : null;
            if (type.ResourceRequired == true && (resourceIds is null || resourceIds.Count == 0))
                throw Refuse(409, "slot_not_available", "No room is free for that session at that time.");

            var (clientId, user) = await EnsureClientAsync(userName, details, ct);
            var key = $"{sessionTypeId}|{start.UtcDateTime:o}|{locationId}";
            var row = await ClaimBookingAsync(user.Id, StudioBooking.KindAppointment, key, clientId, ct);
            if (row.Done is not null) return ToDto(row.Done, zone);
            var claim = row.Claim!;
            claim.StartUtc = start.UtcDateTime;
            claim.EndUtc = end.UtcDateTime;

            try
            {
                var response = await _gw.WriteAsync((token, ro, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = staffId,
                        StartDateTime = SiteRequestTime(zone, start),
                        EndDateTime = SiteRequestTime(zone, end),
                        ResourceIds = resourceIds,
                        ApplyPayment = false,
                        SendEmail = false,
                    },
                }, ro, c), ct);
                if (response.Appointment?.Id is null)
                    throw new UnknownOutcomeException("AddAppointment answered without an appointment id.", null);
                return await RecordBookedAsync(claim, response.Appointment.Id.Value, zone);
            }
            catch (UnknownOutcomeException)
            {
                using var settle = new CancellationTokenSource(SettleBudget);
                try
                {
                    var found = await FindAppointmentAsync(clientId, sessionTypeId.Value, locationId.Value, start, zone, settle.Token);
                    if (found?.Id is not null) return await RecordBookedAsync(claim, found.Id.Value, zone);
                    await ReleaseClaimAsync(claim);
                }
                catch (Exception ex) when (ex is StudioException or OperationCanceledException)
                {
                    throw Refuse(503, "outcome_unknown", "The studio system did not confirm the booking. Please try again.");
                }
                throw Refuse(502, "studio_unavailable", "The studio system did not confirm the booking. Nothing was booked; please try again.");
            }
            catch (MindbodyRefusalException ex)
            {
                await ReleaseClaimAsync(claim);
                throw MapBookingRefusal(ex);
            }
            catch (StudioException)
            {
                await ReleaseClaimAsync(claim);
                throw;
            }
        }, requestAborted);

    /// <summary>Appointment times are sent as the site's wall-clock time, with the site's offset.</summary>
    private static DateTimeOffset SiteRequestTime(TimeZoneInfo zone, DateTimeOffset siteTime) => siteTime;

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, int locationId, DateTimeOffset start, TimeZoneInfo zone, bool needResources, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, complete) = await _gw.ReadAllAsync<Availability>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStartDate = StudioReference.DayParam(zone, day),
                RequestEndDate = StudioReference.DayParam(zone, day),
                RequestIncludeResourceAvailability = needResources ? true : null,
                RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);
        var hit = items
            .Where(a => a.StartDateTime is not null && a.Staff?.Id is not null)
            .Where(a =>
            {
                var s = StudioReference.FromSiteWall(zone, a.StartDateTime!.Value);
                var lastStart = a.BookableEndDateTime is null ? s : StudioReference.FromSiteWall(zone, a.BookableEndDateTime.Value);
                return s <= start && start <= lastStart;
            })
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (hit is null) StudioReference.RequireComplete(complete);
        return hit;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, int locationId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, complete) = await _gw.ReadAllAsync<Appointment>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = StudioReference.DayParam(zone, day), RequestEndDate = StudioReference.DayParam(zone, day),
                RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        var hit = items.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.LocationId == locationId
            && a.StartDateTime is not null && StudioReference.FromSiteWall(zone, a.StartDateTime.Value) == start
            && !IsCancelledAppointment(a));
        if (hit is null) StudioReference.RequireComplete(complete);
        return hit;
    }

    private static bool IsCancelledAppointment(Appointment a) =>
        a.Status is not null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"));

    // =================================================================== claims

    private sealed record ClaimResult(StudioBooking? Claim, StudioBooking? Done);

    /// <summary>
    /// Claims (user, kind, target) in our database before Mindbody is called. The primary key refuses the
    /// second request; it then gets the stored booking (a retry of a request that already succeeded), or
    /// waits for the first to finish.
    /// </summary>
    private async Task<ClaimResult> ClaimBookingAsync(string userId, string kind, string target, string clientId, CancellationToken ct)
    {
        var claim = new StudioBooking
        {
            UserId = userId, Kind = kind, TargetKey = target, State = StudioBooking.Claimed,
            MindbodyClientId = clientId, ClaimedAtUtc = _clock.GetUtcNow().UtcDateTime,
        };
        try
        {
            _db.StudioBookings.Add(claim);
            await _db.SaveChangesAsync(ct);
            return new ClaimResult(claim, null);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
        }

        var deadline = _clock.GetUtcNow() + WaitForOther;
        while (true)
        {
            var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.UserId == userId && b.Kind == kind && b.TargetKey == target, ct);
            if (existing is null)
            {
                // released in the meantime: try to claim again
                try
                {
                    var again = new StudioBooking { UserId = userId, Kind = kind, TargetKey = target, MindbodyClientId = clientId, ClaimedAtUtc = _clock.GetUtcNow().UtcDateTime };
                    _db.StudioBookings.Add(again);
                    await _db.SaveChangesAsync(ct);
                    return new ClaimResult(again, null);
                }
                catch (Exception ex) when (IsDuplicateKey(ex)) { continue; }
            }
            if (existing.State == StudioBooking.Booked) return new ClaimResult(null, existing);

            var stale = _clock.GetUtcNow().UtcDateTime - existing.ClaimedAtUtc > StaleClaim;
            if (existing.State == StudioBooking.Cancelled || (existing.State == StudioBooking.Claimed && stale))
            {
                // Re-claim by a version-checked update: only one caller wins.
                var tracked = await _db.StudioBookings.FirstAsync(b => b.UserId == userId && b.Kind == kind && b.TargetKey == target, ct);
                try
                {
                    tracked.State = StudioBooking.Claimed;
                    tracked.BookingId = null;
                    tracked.MindbodyClientId = clientId;
                    tracked.ClaimedAtUtc = _clock.GetUtcNow().UtcDateTime;
                    tracked.Version = Guid.NewGuid();
                    await _db.SaveChangesAsync(ct);
                    return new ClaimResult(tracked, null);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(tracked).State = EntityState.Detached;
                    continue;
                }
            }
            if (_clock.GetUtcNow() >= deadline)
                throw Refuse(409, "booking_in_progress", "That booking is already being made. Try again in a moment.");
            await Task.Delay(250, ct);
        }
    }

    private async Task<StudioBookingDto> RecordBookedAsync(StudioBooking claim, long bookingId, TimeZoneInfo zone)
    {
        claim.State = StudioBooking.Booked;
        claim.BookingId = bookingId;
        claim.Version = Guid.NewGuid();
        // The write has happened: record it even when the request deadline has passed.
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(claim, zone);
    }

    private async Task ReleaseClaimAsync(StudioBooking claim)
    {
        try
        {
            _db.StudioBookings.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release a booking claim");
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    private static StudioBookingDto ToDto(StudioBooking b, TimeZoneInfo zone)
    {
        var start = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.StartUtc ?? default, DateTimeKind.Utc)), zone);
        var end = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.EndUtc ?? b.StartUtc ?? default, DateTimeKind.Utc)), zone);
        return new StudioBookingDto(b.BookingId ?? 0, b.Kind, b.ClassId, StudioReference.Format(start), StudioReference.Format(end), "booked");
    }

    // =================================================================== 4. cancel

    public Task<StudioCancelDto> CancelAsync(string userName, string kind, long bookingId, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var user = await RequireUserAsync(userName);
            var zone = await _ref.GetZoneAsync(ct);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserId == user.Id && b.Kind == kind && b.BookingId == bookingId, ct);
                if (row is null) throw Refuse(404, "booking_not_found", "You have no such booking.");
                if (row.State == StudioBooking.Cancelled) return new StudioCancelDto(bookingId, kind, "cancelled");

                var staleCancelling = row.State == StudioBooking.Cancelling && _clock.GetUtcNow().UtcDateTime - row.ClaimedAtUtc > StaleClaim;
                if (row.State == StudioBooking.Cancelling && !staleCancelling)
                {
                    // someone else is cancelling it: wait for them, then report what they did
                    var deadline = _clock.GetUtcNow() + WaitForOther;
                    while (_clock.GetUtcNow() < deadline)
                    {
                        await Task.Delay(250, ct);
                        await _db.Entry(row).ReloadAsync(ct);
                        if (row.State == StudioBooking.Cancelled) return new StudioCancelDto(bookingId, kind, "cancelled");
                        if (row.State != StudioBooking.Cancelling) break;
                    }
                    if (row.State == StudioBooking.Cancelling) throw Refuse(409, "cancel_in_progress", "That booking is already being cancelled. Try again in a moment.");
                    continue;
                }
                if (row.State != StudioBooking.Booked && !staleCancelling) throw Refuse(409, "booking_not_cancellable", "That booking cannot be cancelled.");

                try
                {
                    row.State = StudioBooking.Cancelling;
                    row.ClaimedAtUtc = _clock.GetUtcNow().UtcDateTime;
                    row.Version = Guid.NewGuid();
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(row).State = EntityState.Detached;
                    continue; // lost the race: look again
                }

                await DoCancelAsync(row, bookingId, zone, ct);
                return new StudioCancelDto(bookingId, kind, "cancelled");
            }
            throw Refuse(409, "cancel_in_progress", "That booking is being changed. Try again in a moment.");
        }, requestAborted);

    private async Task DoCancelAsync(StudioBooking row, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            if (row.Kind == StudioBooking.KindClass)
            {
                if (row.ClassId is null || bookingId > int.MaxValue) throw Refuse(422, "booking_not_cancellable", "That booking cannot be cancelled here.");
                await _gw.WriteAsync((token, ro, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = row.ClassId.Value, ClientId = row.MindbodyClientId, VisitId = (int)bookingId, SendEmail = false,
                    },
                }, ro, c), ct);
            }
            else
            {
                await _gw.WriteAsync((token, ro, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, ro, c), ct);
            }
            await RecordCancelledAsync(row);
        }
        catch (UnknownOutcomeException)
        {
            using var settle = new CancellationTokenSource(SettleBudget);
            bool? cancelled = null;
            try { cancelled = await IsCancelledInStudioAsync(row, bookingId, zone, settle.Token); }
            catch (Exception ex) when (ex is StudioException or OperationCanceledException) { }
            if (cancelled == true) { await RecordCancelledAsync(row); return; }
            if (cancelled == false) await RevertToBookedAsync(row);
            // unknown (the re-read failed too): leave "Cancelling"; the next cancel request settles it
            throw Refuse(503, "outcome_unknown", "The studio system did not confirm the cancellation. Please try again.");
        }
        catch (MindbodyRefusalException ex)
        {
            // "Already gone" answers are still success for the shopper: check what the studio holds.
            using var settle = new CancellationTokenSource(SettleBudget);
            bool? cancelled = null;
            try { cancelled = await IsCancelledInStudioAsync(row, bookingId, zone, settle.Token); }
            catch (Exception e) when (e is StudioException or OperationCanceledException) { }
            if (cancelled == true) { await RecordCancelledAsync(row); return; }
            await RevertToBookedAsync(row);
            throw Refuse(422, "cancel_refused", $"The studio would not cancel that booking ({ex.Code ?? "refused"}). It may be too late to cancel.");
        }
        catch (StudioException)
        {
            await RevertToBookedAsync(row);
            throw;
        }
    }

    /// <summary>true = the studio no longer holds the booking, false = it still does.</summary>
    private async Task<bool> IsCancelledInStudioAsync(StudioBooking row, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        if (row.Kind == StudioBooking.KindClass)
        {
            var start = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc ?? default, DateTimeKind.Utc)), zone);
            var day = DateOnly.FromDateTime(start.DateTime);
            var (visits, complete) = await _gw.ReadAllAsync<Visit>(async (token, offset, limit, c) =>
            {
                var r = await _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestClientId = row.MindbodyClientId,
                    RequestStartDate = StudioReference.DayParam(zone, day), RequestEndDate = StudioReference.DayParam(zone, day),
                    RequestLimit = limit, RequestOffset = offset,
                }, null, c);
                return (r.Visits, r.PaginationResponse?.TotalResults);
            }, ct);
            var live = visits.Any(v => v.ClassId == row.ClassId && !IsCancelledVisit(v));
            if (live) return false;
            StudioReference.RequireComplete(complete || visits.Count > 0);
            return true;
        }
        var start2 = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc ?? default, DateTimeKind.Utc)), zone);
        var day2 = DateOnly.FromDateTime(start2.DateTime);
        var (apps, complete2) = await _gw.ReadAllAsync<Appointment>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClientId = row.MindbodyClientId,
                RequestStartDate = StudioReference.DayParam(zone, day2), RequestEndDate = StudioReference.DayParam(zone, day2),
                RequestLimit = limit, RequestOffset = offset,
            }, null, c);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        var liveApp = apps.Any(a => a.Id == bookingId && !IsCancelledAppointment(a));
        if (liveApp) return false;
        StudioReference.RequireComplete(complete2 || apps.Count > 0);
        return true;
    }

    private async Task RecordCancelledAsync(StudioBooking row)
    {
        row.State = StudioBooking.Cancelled;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task RevertToBookedAsync(StudioBooking row)
    {
        try
        {
            row.State = StudioBooking.Booked;
            row.Version = Guid.NewGuid();
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not put a booking back to Booked");
        }
    }

    // =================================================================== 5. trainers

    public Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var (staff, complete) = await _gw.ReadAllAsync<Staff>(async (token, offset, limit, c) =>
            {
                var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestIncludeInactive = true,
                    RequestLimit = limit, RequestOffset = offset,
                }, null, c);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            }, ct);
            var trainers = staff
                .Where(s => s.Id is null or > 0) // negative ids are Mindbody's own system accounts, not people
                .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.MobilePhone,
                    s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                    s.Active != false, s.ClassTeacher == true, s.AppointmentInstructor == true))
                .ToList();
            return new StudioTrainerListDto(trainers, complete);
        }, requestAborted);
}
