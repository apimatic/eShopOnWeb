using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using Req = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features on top of Mindbody. One instance per request.</summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxRangeDays = 90;
    private const int MaxSlots = 2000;
    private const string AppointmentType = "Appointment";

    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PendingStale = TimeSpan.FromSeconds(60);

    private readonly StudioGateway _gw;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // =================================================================================================
    // 1. Classes
    // =================================================================================================

    public async Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var now = _gw.UtcNow;
        var today = StudioTime.Today(zone, now);

        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("invalid_range", "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays)
            throw StudioException.BadRequest("range_too_large", $"The range may cover at most {MaxRangeDays} days.");

        var (classes, truncated) = await FetchClassesAsync(start, end, ids: null, shopperView: true, ct);

        var list = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            var dto = ToShopperClass(c, zone, now);
            if (dto is not null) list.Add(dto);
        }

        return new ClassListResponse(start, end, list.OrderBy(c => c.StartTime).ToList(), truncated);
    }

    private static StudioClassDto? ToShopperClass(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (!IsAttendable(c, out var full)) return null;
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return null;

        var start = StudioTime.FromSdkWall(c.StartDateTime.Value, zone);
        var end = StudioTime.FromSdkWall(c.EndDateTime.Value, zone);
        if (start is null || end is null || start.Value <= now) return null; // already started or ended

        return new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, start.Value, end.Value,
            c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName ?? c.Staff?.FirstName,
            full, c.IsWaitlistAvailable == true);
    }

    /// <summary>Shoppers can attend an active, un-cancelled class open to online sign-up with room (or a waitlist).</summary>
    private static bool IsAttendable(Class c, out bool full)
    {
        full = false;
        if (c.Active != true || c.IsCanceled == true) return false;
        if ((c.WebCapacity ?? 0) <= 0) return false; // staff-only: no online sign-up

        full = (c.TotalBooked ?? 0) >= (c.MaxCapacity ?? 0) || (c.WebBooked ?? 0) >= (c.WebCapacity ?? 0);
        return !full || c.IsWaitlistAvailable == true;
    }

    private async Task<(List<Class> Classes, bool Truncated)> FetchClassesAsync(
        DateOnly from, DateOnly to, IReadOnlyList<int>? ids, bool shopperView, CancellationToken ct)
    {
        var all = new List<Class>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var off = offset;
            var response = await _gw.ReadAsync((token, c) => _gw.Client.ClassApi.GetClasses(
                new Req.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestStartDateTime = StudioTime.QueryDate(from),
                    RequestEndDateTime = StudioTime.QueryDate(to),
                    RequestClassIds = ids,
                    // explicit: the defaults would silently widen or narrow what the shopper sees
                    RequestHideCanceledClasses = shopperView ? true : null,
                    RequestSchedulingWindow = shopperView ? true : null,
                    RequestLimit = PageSize,
                    RequestOffset = off,
                }, shopperView ? StudioGateway.AnonReadOptions : StudioGateway.ReadOptions, c), staff: !shopperView, ct);

            var items = response.Classes ?? Array.Empty<Class>();
            all.AddRange(items);
            offset += items.Count;

            var total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) return (all, false);
        }
        return (all, true);
    }

    // =================================================================================================
    // 2. Session times
    // =================================================================================================

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("missing_session_type", "'sessionTypeId' is required.");
        if (from is null || to is null) throw StudioException.BadRequest("missing_dates", "'from' and 'to' are required.");
        if (to < from) throw StudioException.BadRequest("invalid_range", "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxRangeDays)
            throw StudioException.BadRequest("range_too_large", $"The range may cover at most {MaxRangeDays} days.");

        var zone = await _gw.GetZoneAsync(ct);
        var type = await GetBookableSessionTypeAsync(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength!.Value;

        var response = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
            }, StudioGateway.AnonReadOptions, c), staff: false, ct);

        var times = ParseTimes(response.SessionTypeActiveSessionTimes?
            .Where(s => s.SessionTypeId == sessionTypeId.Value).SelectMany(s => s.ActiveSessionTimes ?? Array.Empty<string>()));

        var now = _gw.UtcNow;
        var slots = new List<SlotDto>();
        DateOnly? nextFrom = null;
        for (var day = from.Value; day <= to.Value && nextFrom is null; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var start = StudioTime.FromWall(day.ToDateTime(t), zone);
                if (start is null || start.Value <= now) continue; // gone or not a real time

                if (slots.Count >= MaxSlots) { nextFrom = day; break; }
                var endInstant = start.Value.ToUniversalTime().AddMinutes(length);
                slots.Add(new SlotDto(start.Value, StudioTime.FromUtc(endInstant, zone)));
            }
        }

        return new SlotListResponse(sessionTypeId.Value, type.Name, from.Value, to.Value, slots, nextFrom is not null, nextFrom);
    }

    private static List<TimeOnly> ParseTimes(IEnumerable<string>? raw)
    {
        var set = new SortedSet<TimeOnly>();
        foreach (var s in raw ?? Array.Empty<string>())
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) set.Add(t);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) set.Add(TimeOnly.FromDateTime(dt.DateTime));
        }
        return set.ToList();
    }

    /// <summary>A session type the studio offers online as a one-to-one appointment, with a length.</summary>
    private async Task<SessionType> GetBookableSessionTypeAsync(int id, CancellationToken ct)
    {
        for (var offset = 0; offset < MaxPages * PageSize;)
        {
            var off = offset;
            var response = await _gw.ReadAsync((token, c) => _gw.Client.SiteApi.GetSessionTypes(
                new Req.SiteApi.GetSessionTypesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    RequestOnlineOnly = true,
                    RequestLimit = PageSize,
                    RequestOffset = off,
                }, StudioGateway.AnonReadOptions, c), staff: false, ct);

            var items = response.SessionTypes ?? Array.Empty<SessionType>();
            var match = items.FirstOrDefault(s => s.Id == id);
            if (match is not null)
            {
                if (!string.Equals(match.Type?.ToString(), AppointmentType, StringComparison.OrdinalIgnoreCase))
                    throw StudioException.Unprocessable("not_a_session_type", "That is not a one-to-one session type.");
                if (match.DefaultTimeLength is not > 0)
                    throw StudioException.Unprocessable("no_session_length", "That session type has no set length, so its times cannot be listed.");
                return match;
            }

            offset += items.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }
        throw StudioException.NotFound("unknown_session_type", "The studio does not offer that session type online.");
    }

    // =================================================================================================
    // 3a. The shopper as a studio client
    // =================================================================================================

    private async Task<string> EnsureClientAsync(string userName, ClientProfileBody? profile, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == userName, ct);
            if (link is { State: StudioClientLink.Linked, MindbodyClientId: not null }) return link.MindbodyClientId;

            if (link is null)
            {
                var email = await GetEmailAsync(userName);
                var data = await ValidateProfileAsync(profile, ct);

                link = new StudioClientLink { UserName = userName, HomeLocationId = data.HomeLocationId };
                _db.StudioClientLinks.Add(link);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsDuplicate(ex))
                {
                    // another request of this shopper holds the claim: look at what it did
                    _db.Entry(link).State = EntityState.Detached;
                    continue;
                }

                return await CreateClientAsync(link, email, profile!, data, ct);
            }

            // Pending: another request is creating the client (or died doing it)
            var settled = await WaitForLinkAsync(link, ct);
            if (settled is not null) return settled;

            if (DateTime.UtcNow - link.CreatedUtc > PendingStale)
            {
                var email = await GetEmailAsync(userName);
                var found = await FindExistingClientAsync(email, profile?.FirstName, profile?.LastName, ct);
                if (found is not null)
                {
                    await MarkLinkedAsync(link, found, ct);
                    return found;
                }
                // nothing was created: drop the stale claim and go round again
                _db.StudioClientLinks.Remove(link);
                try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
                _db.ChangeTracker.Clear();
                continue;
            }
            throw StudioException.Conflict("client_in_progress", "Your studio profile is being created. Try again in a moment.");
        }
        throw StudioException.Conflict("client_in_progress", "Your studio profile is being created. Try again in a moment.");
    }

    private async Task<string?> WaitForLinkAsync(StudioClientLink link, CancellationToken ct)
    {
        var until = DateTime.UtcNow + PendingWait;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(400, ct);
            await _db.Entry(link).ReloadAsync(ct);
            if (link is { State: StudioClientLink.Linked, MindbodyClientId: not null }) return link.MindbodyClientId;
        }
        return null;
    }

    private async Task<string> CreateClientAsync(StudioClientLink link, string email, ClientProfileBody p, ProfileData data, CancellationToken ct)
    {
        try
        {
            var response = await _gw.WriteAsync((token, c) => _gw.Client.ClientApi.AddClient(
                new Req.ClientApi.AddClientOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientRequest
                    {
                        FirstName = p.FirstName!.Trim(),
                        LastName = p.LastName!.Trim(),
                        Email = email,
                        AddressLine1 = p.AddressLine1!.Trim(),
                        City = p.City!.Trim(),
                        State = p.State!.Trim(),
                        PostalCode = p.PostalCode!.Trim(),
                        BirthDate = StudioTime.QueryDate(p.BirthDate!.Value), // noon UTC: the date survives the SDK's UTC rewrite
                        MobilePhone = p.MobilePhone!.Trim(),
                        ReferredBy = data.ReferredBy,
                        HomeLocation = new Location { Id = data.HomeLocationId },
                    },
                }, StudioGateway.WriteOptions, c), refusalStatus: 422, ct);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id)) throw new AmbiguousWriteException(new InvalidOperationException("No client id returned."));
            await MarkLinkedAsync(link, id, ct);
            return id;
        }
        catch (AmbiguousWriteException)
        {
            // the connection failed after the studio may have acted: look the client up by what we sent
            try
            {
                var found = await FindExistingClientAsync(email, p.FirstName, p.LastName, ct);
                if (found is not null)
                {
                    await MarkLinkedAsync(link, found, ct);
                    return found;
                }
                await ReleaseLinkAsync(link);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // could not even look: leave the claim Pending, the next request settles it
                _logger.LogWarning(ex, "Could not settle client creation for {User}; left pending.", link.UserName);
            }
            throw StudioException.Unavailable("The studio did not confirm your profile. Please try again.");
        }
        catch (StudioException)
        {
            await ReleaseLinkAsync(link);
            throw;
        }
    }

    private async Task MarkLinkedAsync(StudioClientLink link, string clientId, CancellationToken ct)
    {
        link.State = StudioClientLink.Linked;
        link.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseLinkAsync(StudioClientLink link)
    {
        try
        {
            _db.StudioClientLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the client claim for {User}.", link.UserName);
        }
    }

    private async Task<string?> FindExistingClientAsync(string email, string? first, string? last, CancellationToken ct)
    {
        var response = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetClientDuplicates(
            new Req.ClientApi.GetClientDuplicatesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestEmail = email,
                RequestFirstName = first,
                RequestLastName = last,
            }, StudioGateway.ReadOptions, c), staff: true, ct);

        var matches = (response.ClientDuplicates ?? Array.Empty<ClientDuplicate>())
            .Where(d => string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase) &&
                        (first is null || string.Equals(d.FirstName, first.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                        (last is null || string.Equals(d.LastName, last.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return matches.Count == 1 ? matches[0].Id : null;
    }

    private async Task<string> GetEmailAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        if (user is null) throw StudioException.NotFound("unknown_user", "Your account was not found.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.Unprocessable("email_required", "Your account has no e-mail address, which the studio needs.");
        return user.Email;
    }

    private record ProfileData(int HomeLocationId, string? ReferredBy);

    /// <summary>First-booking checks: everything the studio asks of a new client, against what the studio really offers.</summary>
    private async Task<ProfileData> ValidateProfileAsync(ClientProfileBody? p, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need("firstName", p?.FirstName);
        Need("lastName", p?.LastName);
        if (p?.HomeLocationId is null) missing.Add("homeLocationId");
        Need("addressLine1", p?.AddressLine1);
        Need("city", p?.City);
        Need("state", p?.State);
        Need("postalCode", p?.PostalCode);
        if (p?.BirthDate is null) missing.Add("birthDate");
        Need("mobilePhone", p?.MobilePhone);
        Need("referredBy", p?.ReferredBy);
        if (missing.Count > 0)
            throw StudioException.BadRequest("profile_incomplete",
                "On your first booking the studio needs: " + string.Join(", ", missing) + ".");

        if (p!.BirthDate > DateOnly.FromDateTime(_gw.UtcNow.UtcDateTime))
            throw StudioException.BadRequest("invalid_birth_date", "The date of birth is in the future.");

        var locations = await _gw.ReadAsync((token, c) => _gw.Client.SiteApi.GetLocations(
            new Req.SiteApi.GetLocationsOperationRequest { SiteId = _gw.SiteId }, StudioGateway.AnonReadOptions, c), staff: false, ct);
        if (!(locations.Locations ?? Array.Empty<Location>()).Any(l => l.Id == p.HomeLocationId))
            throw StudioException.BadRequest("unknown_location", "That is not one of the studio's locations.");

        var referrals = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetClientReferralTypes(
            new Req.ClientApi.GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId }, StudioGateway.AnonReadOptions, c), staff: false, ct);
        var referral = (referrals.ReferralTypes ?? Array.Empty<string>())
            .FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("unknown_referral",
                "'referredBy' must be one of: " + string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");

        // anything else the site requires that we do not collect is refused with its name, never invented
        var required = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetRequiredClientFields(
            new Req.ClientApi.GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token },
            StudioGateway.ReadOptions, c), staff: true, ct);
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation", "HomeLocationId",
        };
        var extra = (required.RequiredClientFields ?? Array.Empty<string>()).Where(f => !collected.Contains(f)).ToList();
        if (extra.Count > 0)
            throw StudioException.Unprocessable("profile_unsupported",
                "The studio also requires " + string.Join(", ", extra) + ", which the app cannot collect yet.");

        return new ProfileData(p.HomeLocationId!.Value, referral);
    }

    // =================================================================================================
    // 3b. Book a class
    // =================================================================================================

    public Task<(BookingResponse Booking, bool Created)> BookClassAsync(string userName, BookClassBody body, CancellationToken ct)
    {
        if (body.ClassId is null) throw StudioException.BadRequest("missing_class", "'classId' is required.");
        return BookClassCoreAsync(userName, body.ClassId.Value, body, shopperView: true, ct);
    }

    private async Task<(BookingResponse Booking, bool Created)> BookClassCoreAsync(
        string userName, int classId, ClientProfileBody? profile, bool shopperView, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);

        // a replay of a request that already completed answers with that result
        var done = await _db.StudioBookingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserName == userName && c.Kind == StudioBookingClaim.KindClass &&
                                      c.Target == classId.ToString(CultureInfo.InvariantCulture) && c.State == StudioBookingClaim.Completed, ct);
        if (done?.ResultJson is not null)
            return (JsonSerializer.Deserialize<BookingResponse>(done.ResultJson)!, false);

        var clientId = shopperView
            ? await EnsureClientAsync(userName, profile, ct)
            : await GetLinkedClientAsync(userName, ct);

        var cls = await FindClassAsync(classId, shopperView, ct);
        var waitlist = false;
        if (shopperView)
        {
            if (!IsAttendable(cls, out var full)) throw StudioException.NotFound("class_unavailable", "That class is not open for booking.");
            waitlist = full;
        }
        else
        {
            if (cls.IsCanceled == true) throw StudioException.Conflict("class_cancelled", "That class has been cancelled.");
            waitlist = (cls.TotalBooked ?? 0) >= (cls.MaxCapacity ?? 0) && cls.IsWaitlistAvailable == true;
            if ((cls.TotalBooked ?? 0) >= (cls.MaxCapacity ?? 0) && !waitlist)
                throw StudioException.Conflict("class_full", "That class is full.");
        }

        var start = StudioTime.FromSdkWall(cls.StartDateTime!.Value, zone);
        var end = StudioTime.FromSdkWall(cls.EndDateTime!.Value, zone);
        if (start is null || end is null) throw StudioException.Conflict("class_unavailable", "That class has no valid time.");
        if (start.Value <= _gw.UtcNow) throw StudioException.Conflict("class_started", "That class has already started.");

        return await BookWithClaimAsync(userName, StudioBookingClaim.KindClass, classId.ToString(CultureInfo.InvariantCulture),
            doWrite: async (c) =>
            {
                var response = await _gw.WriteAsync((token, cc) => _gw.Client.ClassApi.AddClientToClass(
                    new Req.ClassApi.AddClientToClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new AddClientToClassRequest
                        {
                            ClientId = clientId,
                            ClassId = classId,
                            Waitlist = waitlist ? true : null,
                            SendEmail = false,
                        },
                    }, StudioGateway.WriteOptions, cc), refusalStatus: 409, c);

                var visitId = response.Visit?.Id;
                if (visitId is null) throw new AmbiguousWriteException(new InvalidOperationException("No visit id returned."));
                return new BookingResponse(visitId.Value.ToString(CultureInfo.InvariantCulture), StudioBookingClaim.KindClass,
                    start.Value, end.Value, waitlist);
            },
            reconcile: async (c) =>
            {
                var day = DateOnly.FromDateTime(cls.StartDateTime!.Value.DateTime);
                var visits = await ReadVisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), c);
                var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
                return visit?.Id is null
                    ? null
                    : new BookingResponse(visit.Id.Value.ToString(CultureInfo.InvariantCulture), StudioBookingClaim.KindClass, start.Value, end.Value, waitlist);
            },
            ct);
    }

    private async Task<Class> FindClassAsync(int classId, bool shopperView, CancellationToken ct)
    {
        // Mindbody answers an id lookup only inside a date window, so search a wide one
        var zone = await _gw.GetZoneAsync(ct);
        var today = StudioTime.Today(zone, _gw.UtcNow);
        var (classes, _) = await FetchClassesAsync(today.AddDays(-1), today.AddDays(400), new[] { classId }, shopperView, ct);
        var match = classes.FirstOrDefault(c => c.Id == classId);
        if (match is null || match.StartDateTime is null || match.EndDateTime is null)
            throw StudioException.NotFound("class_not_found", "No such class in the timetable.");
        return match;
    }

    private async Task<List<Visit>> ReadVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var response = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetClientVisits(
            new Req.ClientApi.GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.QueryDate(from),
                RequestEndDate = StudioTime.QueryDate(to),
                RequestLimit = PageSize,
            }, StudioGateway.ReadOptions, c), staff: true, ct);

        var total = response.PaginationResponse?.TotalResults;
        if (total is not null && total > (response.Visits?.Count ?? 0))
            throw StudioException.Unavailable("Could not verify your bookings right now.");
        return (response.Visits ?? Array.Empty<Visit>()).Where(v => v.ClientId == clientId).ToList();
    }

    private async Task<string> GetLinkedClientAsync(string userName, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
        if (link is not { State: StudioClientLink.Linked, MindbodyClientId: not null })
            throw StudioException.Unprocessable("no_studio_profile", "That shopper has no studio profile yet: they must make a first booking themselves.");
        return link.MindbodyClientId;
    }

    // =================================================================================================
    // 3c. Book a one-to-one session
    // =================================================================================================

    public async Task<(BookingResponse Booking, bool Created)> BookAppointmentAsync(string userName, BookAppointmentBody body, CancellationToken ct)
    {
        if (body.SessionTypeId is null) throw StudioException.BadRequest("missing_session_type", "'sessionTypeId' is required.");
        if (body.StartTime is null) throw StudioException.BadRequest("missing_start_time", "'startTime' is required.");

        var zone = await _gw.GetZoneAsync(ct);
        var type = await GetBookableSessionTypeAsync(body.SessionTypeId.Value, ct);
        if (type.ResourceRequired == true)
            throw StudioException.Unprocessable("resource_required", "That session type needs a room or resource, which the app cannot book yet.");

        var startUtc = body.StartTime.Value.ToUniversalTime();
        var start = StudioTime.FromUtc(startUtc, zone);
        if (start <= _gw.UtcNow) throw StudioException.BadRequest("in_the_past", "That time has already passed.");
        var end = StudioTime.FromUtc(startUtc.AddMinutes(type.DefaultTimeLength!.Value), zone);

        var target = string.Create(CultureInfo.InvariantCulture, $"{body.SessionTypeId}:{startUtc:yyyyMMddTHHmm}Z");

        var done = await _db.StudioBookingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserName == userName && c.Kind == StudioBookingClaim.KindAppointment &&
                                      c.Target == target && c.State == StudioBookingClaim.Completed, ct);
        if (done?.ResultJson is not null)
            return (JsonSerializer.Deserialize<BookingResponse>(done.ResultJson)!, false);

        // must be one of the type's start times for that day
        var times = await ReadActiveTimesAsync(body.SessionTypeId.Value, ct);
        if (!times.Contains(TimeOnly.FromDateTime(start.DateTime)))
            throw StudioException.Unprocessable("not_a_session_time", "A session of that type cannot start at that time.");

        var clientId = await EnsureClientAsync(userName, body, ct);

        // and a trainer must really be free then
        var slot = await FindAvailabilityAsync(body.SessionTypeId.Value, start.DateTime, body.StaffId, ct);

        return await BookWithClaimAsync(userName, StudioBookingClaim.KindAppointment, target,
            doWrite: async (c) =>
            {
                var response = await _gw.WriteAsync((token, cc) => _gw.Client.AppointmentApi.AddAppointment(
                    new Req.AppointmentApi.AddAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = slot.LocationId,
                            SessionTypeId = body.SessionTypeId,
                            StaffId = slot.StaffId,
                            StartDateTime = start.ToUniversalTime(), // the studio reads the Z as a true UTC instant (sandbox-verified)
                            EndDateTime = end.ToUniversalTime(),
                            StaffRequested = body.StaffId is not null ? true : null,
                            SendEmail = false,
                        },
                    }, StudioGateway.WriteOptions, cc), refusalStatus: 409, c);

                var id = response.Appointment?.Id;
                if (id is null) throw new AmbiguousWriteException(new InvalidOperationException("No appointment id returned."));
                return new BookingResponse(id.Value.ToString(CultureInfo.InvariantCulture), StudioBookingClaim.KindAppointment, start, end, false);
            },
            reconcile: async (c) =>
            {
                var found = await ReadAppointmentsAsync(clientId, DateOnly.FromDateTime(start.DateTime), c);
                var appt = found.FirstOrDefault(a => a.SessionTypeId == body.SessionTypeId &&
                                                     (a.StartDateTime?.DateTime == start.DateTime || a.StartDateTime?.DateTime == startUtc.DateTime) &&
                                                     !IsCancelled(a));
                return appt?.Id is null
                    ? null
                    : new BookingResponse(appt.Id.Value.ToString(CultureInfo.InvariantCulture), StudioBookingClaim.KindAppointment, start, end, false);
            },
            ct);
    }

    private async Task<List<TimeOnly>> ReadActiveTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, StudioGateway.AnonReadOptions, c), staff: false, ct);
        return ParseTimes(response.SessionTypeActiveSessionTimes?
            .Where(s => s.SessionTypeId == sessionTypeId).SelectMany(s => s.ActiveSessionTimes ?? Array.Empty<string>()));
    }

    private record Availability_(long StaffId, int LocationId);

    private async Task<Availability_> FindAvailabilityAsync(int sessionTypeId, DateTime startWall, long? staffId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        for (var offset = 0; offset < MaxPages * PageSize;)
        {
            var off = offset;
            var response = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetBookableItems(
                new Req.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = new[] { sessionTypeId },
                    RequestStartDate = StudioTime.QueryDate(day),
                    RequestEndDate = StudioTime.QueryDate(day),
                    RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                    RequestLimit = PageSize,
                    RequestOffset = off,
                }, StudioGateway.ReadOptions, c), staff: true, ct);

            var items = response.Availabilities ?? Array.Empty<MindbodyPublicApi.Models.Availability>();
            foreach (var a in items)
            {
                // availability times are the studio's wall clock (the SDK labels them UTC)
                if (a.StartDateTime is null || a.Staff?.Id is null || a.Location?.Id is null) continue;
                var s = a.StartDateTime.Value.DateTime;
                var last = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime;
                if (startWall >= s && (last is null || startWall <= last))
                    return new Availability_(a.Staff.Id.Value, a.Location.Id.Value);
            }

            offset += items.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }
        throw StudioException.Conflict("no_trainer_free", "No trainer is free at that time.");
    }

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, DateOnly day, CancellationToken ct)
    {
        var response = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetStaffAppointments(
            new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.QueryDate(day.AddDays(-1)),
                RequestEndDate = StudioTime.QueryDate(day.AddDays(1)),
                RequestLimit = PageSize,
            }, StudioGateway.ReadOptions, c), staff: true, ct);

        var total = response.PaginationResponse?.TotalResults;
        if (total is not null && total > (response.Appointments?.Count ?? 0))
            throw StudioException.Unavailable("Could not verify your bookings right now.");
        // the filter is not trusted: re-check the owner here
        return (response.Appointments ?? Array.Empty<Appointment>()).Where(a => a.ClientId == clientId).ToList();
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status?.ToString()?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true ||
        a.Status?.ToString()?.Contains("noshow", StringComparison.OrdinalIgnoreCase) == true;

    // =================================================================================================
    // The claim → write → record sequence shared by every booking
    // =================================================================================================

    private async Task<(BookingResponse Booking, bool Created)> BookWithClaimAsync(
        string userName, string kind, string target,
        Func<CancellationToken, Task<BookingResponse>> doWrite,
        Func<CancellationToken, Task<BookingResponse?>> reconcile,
        CancellationToken ct)
    {
        var (claim, owned) = await ClaimAsync(userName, kind, target, ct);

        if (!owned)
        {
            var existing = await ResolveExistingClaimAsync(claim, reconcile, ct);
            if (existing is not null) return (existing, false);
            // a stale pending claim was taken over: carry on and book
        }

        try
        {
            var result = await doWrite(ct);
            await CompleteClaimAsync(claim, result);
            return (result, true);
        }
        catch (AmbiguousWriteException)
        {
            BookingResponse? found;
            try
            {
                found = await reconcile(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // could not look: the claim stays Pending (unknown), the next identical request settles it
                _logger.LogWarning(ex, "Could not settle {Kind} booking {Target} for {User}; left pending.", kind, target, userName);
                throw StudioException.Unavailable("The studio did not confirm the booking. Please try again.");
            }

            if (found is not null)
            {
                await CompleteClaimAsync(claim, found);
                return (found, true);
            }
            await ReleaseClaimAsync(claim);
            throw StudioException.Unavailable("The studio did not confirm the booking. Please try again.");
        }
        catch (StudioException)
        {
            await ReleaseClaimAsync(claim); // the studio refused: nothing was booked
            throw;
        }
    }

    private async Task<(StudioBookingClaim Claim, bool Owned)> ClaimAsync(string userName, string kind, string target, CancellationToken ct)
    {
        var claim = new StudioBookingClaim { UserName = userName, Kind = kind, Target = target };
        _db.StudioBookingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (Exception ex) when (IsDuplicate(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookingClaims.FirstAsync(
            c => c.UserName == userName && c.Kind == kind && c.Target == target, ct);

        if (existing.State == StudioBookingClaim.Cancelled)
        {
            // booked, cancelled, and now booking again: take the row over (one writer wins)
            existing.State = StudioBookingClaim.Pending;
            existing.MindbodyBookingId = null;
            existing.ResultJson = null;
            existing.UpdatedUtc = DateTime.UtcNow;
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

    /// <summary>The claim belongs to another request. Returns its result, or null when a stale claim was taken over.</summary>
    private async Task<BookingResponse?> ResolveExistingClaimAsync(
        StudioBookingClaim claim, Func<CancellationToken, Task<BookingResponse?>> reconcile, CancellationToken ct)
    {
        var until = DateTime.UtcNow + PendingWait;
        while (true)
        {
            if (claim.State == StudioBookingClaim.Completed && claim.ResultJson is not null)
                return JsonSerializer.Deserialize<BookingResponse>(claim.ResultJson);
            if (claim.State == StudioBookingClaim.Cancelling)
                throw StudioException.Conflict("booking_in_progress", "That booking is being cancelled.");
            if (DateTime.UtcNow >= until) break;

            await Task.Delay(400, ct);
            await _db.Entry(claim).ReloadAsync(ct);
        }

        if (DateTime.UtcNow - claim.UpdatedUtc <= PendingStale)
            throw StudioException.Conflict("booking_in_progress", "That booking is already being made. Try again in a moment.");

        // an old pending claim: its request died. Take it over (one wins) and settle it by looking at the studio.
        claim.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw StudioException.Conflict("booking_in_progress", "That booking is already being made. Try again in a moment.");
        }

        var found = await reconcile(ct);
        if (found is not null)
        {
            await CompleteClaimAsync(claim, found);
            return found;
        }
        return null;
    }

    private async Task CompleteClaimAsync(StudioBookingClaim claim, BookingResponse result)
    {
        claim.State = StudioBookingClaim.Completed;
        claim.MindbodyBookingId = result.BookingId;
        claim.ResultJson = JsonSerializer.Serialize(result);
        claim.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseClaimAsync(StudioBookingClaim claim)
    {
        try
        {
            _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the booking claim {Kind}/{Target} for {User}.", claim.Kind, claim.Target, claim.UserName);
        }
    }

    private static bool IsDuplicate(Exception ex) => ex is DbUpdateException or ArgumentException;

    // =================================================================================================
    // 4. Cancel
    // =================================================================================================

    public Task CancelClassAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, StudioBookingClaim.KindClass, bookingId,
            doCancel: async (claim, clientId, c) =>
            {
                if (!int.TryParse(claim.Target, out var classId) || bookingId > int.MaxValue)
                    throw StudioException.NotFound("booking_not_found", "No such booking.");
                await _gw.WriteAsync((token, cc) => _gw.Client.ClassApi.RemoveClientFromClass(
                    new Req.ClassApi.RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = classId,
                            ClientId = clientId,
                            VisitId = (int)bookingId,
                            SendEmail = false,
                        },
                    }, StudioGateway.WriteOptions, cc), refusalStatus: 409, c);
            },
            isGone: async (claim, clientId, c) =>
            {
                var start = JsonSerializer.Deserialize<BookingResponse>(claim.ResultJson!)!.StartTime;
                var day = DateOnly.FromDateTime(start.DateTime);
                var visits = await ReadVisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), c);
                return !visits.Any(v => v.Id == bookingId && v.LateCancelled != true);
            },
            ct);

    public Task CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, StudioBookingClaim.KindAppointment, bookingId,
            doCancel: async (claim, clientId, c) =>
            {
                await _gw.WriteAsync((token, cc) => _gw.Client.AppointmentApi.UpdateAppointment(
                    new Req.AppointmentApi.UpdateAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest
                        {
                            AppointmentId = bookingId,
                            Execute = "cancel",
                            SendEmail = false,
                        },
                    }, StudioGateway.WriteOptions, cc), refusalStatus: 409, c);
            },
            isGone: async (claim, clientId, c) =>
            {
                var start = JsonSerializer.Deserialize<BookingResponse>(claim.ResultJson!)!.StartTime;
                var found = await ReadAppointmentsAsync(clientId, DateOnly.FromDateTime(start.DateTime), c);
                var appt = found.FirstOrDefault(a => a.Id == bookingId);
                return appt is null || IsCancelled(appt);
            },
            ct);

    private async Task CancelAsync(
        string userName, string kind, long bookingId,
        Func<StudioBookingClaim, string, CancellationToken, Task> doCancel,
        Func<StudioBookingClaim, string, CancellationToken, Task<bool>> isGone,
        CancellationToken ct)
    {
        var id = bookingId.ToString(CultureInfo.InvariantCulture);

        // only a booking this shopper made through the app is theirs to cancel; anyone else's is simply not found
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(
            c => c.UserName == userName && c.Kind == kind && c.MindbodyBookingId == id, ct);
        if (claim is null) throw StudioException.NotFound("booking_not_found", "No such booking.");

        if (claim.State == StudioBookingClaim.Cancelled) return; // a repeat of a cancel that already worked

        var clientId = await GetLinkedClientAsync(userName, ct);
        var previous = claim.State;

        if (previous == StudioBookingClaim.Pending)
            throw StudioException.Conflict("booking_in_progress", "That booking is still being made.");

        if (previous == StudioBookingClaim.Cancelling)
        {
            // an earlier cancel did not confirm: look first, so a second cancel is never sent for nothing
            if (await isGone(claim, clientId, ct))
            {
                await SetStateAsync(claim, StudioBookingClaim.Cancelled);
                return;
            }
        }
        else
        {
            claim.State = StudioBookingClaim.Cancelling;
            claim.UpdatedUtc = DateTime.UtcNow;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw StudioException.Conflict("booking_in_progress", "That booking is already being cancelled.");
            }
        }

        try
        {
            await doCancel(claim, clientId, ct);
            await SetStateAsync(claim, StudioBookingClaim.Cancelled);
        }
        catch (AmbiguousWriteException)
        {
            bool gone;
            try
            {
                gone = await isGone(claim, clientId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not settle cancel of {Kind} {Id}; left unknown.", kind, id);
                throw StudioException.Unavailable("The studio did not confirm the cancellation. Please try again.");
            }

            if (gone)
            {
                await SetStateAsync(claim, StudioBookingClaim.Cancelled);
                return;
            }
            throw StudioException.Unavailable("The studio did not confirm the cancellation. Please try again.");
        }
        catch (StudioException)
        {
            await SetStateAsync(claim, StudioBookingClaim.Completed); // refused: still booked
            throw;
        }
    }

    private async Task SetStateAsync(StudioBookingClaim claim, string state)
    {
        claim.State = state;
        claim.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // =================================================================================================
    // 5. Trainers (front desk)
    // =================================================================================================

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var all = new List<Staff>();
        var offset = 0;
        var truncated = true;
        for (var page = 0; page < MaxPages; page++)
        {
            var off = offset;
            var response = await _gw.ReadAsync((token, c) => _gw.Client.StaffApi.GetStaff(
                new Req.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token, // without a staff token the studio hides every contact detail
                    RequestIncludeInactive = true, // every trainer, not only the active ones
                    RequestLimit = PageSize,
                    RequestOffset = off,
                }, StudioGateway.ReadOptions, c), staff: true, ct);

            var items = response.StaffMembers ?? Array.Empty<Staff>();
            all.AddRange(items);
            offset += items.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) { truncated = false; break; }
        }

        // a masked answer carries only name, id, bio, display name and image: the full 'Name' is absent too
        var masked = all.Count > 0 && all.All(s => string.IsNullOrEmpty(s.Name) && string.IsNullOrEmpty(s.Email) &&
                                                   string.IsNullOrEmpty(s.MobilePhone) && string.IsNullOrEmpty(s.HomePhone));
        if (masked) _logger.LogWarning("The studio returned trainers without contact details: the staff user may lack permission.");

        var trainers = all.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
            s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
            s.Bio, s.ImageUrl, s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
        return new TrainerListResponse(trainers, truncated, masked);
    }

    // =================================================================================================
    // 6. Book for a shopper (front desk)
    // =================================================================================================

    public async Task<(BookingResponse Booking, bool Created)> AdminBookClassAsync(AdminBookClassBody body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Shopper)) throw StudioException.BadRequest("missing_shopper", "'shopper' is required.");
        if (body.ClassId is null) throw StudioException.BadRequest("missing_class", "'classId' is required.");

        var shopper = body.Shopper.Trim();
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        if (user?.UserName is null) throw StudioException.NotFound("unknown_shopper", "No such shopper.");

        return await BookClassCoreAsync(user.UserName, body.ClassId.Value, profile: null, shopperView: false, ct);
    }
}
