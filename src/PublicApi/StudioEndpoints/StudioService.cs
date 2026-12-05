using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio classes, session times, bookings and trainers, backed by Mindbody.</summary>
public class StudioService
{
    private static readonly TimeSpan WaitStep = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StalePending = TimeSpan.FromMinutes(2);
    private const int MaxClassRangeDays = 366;
    private const int MaxSlotRangeDays = 3660;

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, SiteClock clock, ClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _clock = clock;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    private string Site => _gw.SiteId;
    private DateTimeOffset DayStart(DateOnly day) => _clock.Day(day);

    /// <summary>
    /// Mindbody reads the digits of a date-time in a request BODY as the studio's wall-clock time and
    /// ignores its offset, while the SDK writes the instant in UTC: so the wall-clock time is carried as UTC.
    /// (Dates in the query string are real instants and need no such care.)
    /// </summary>
    private static DateTimeOffset WallAsBody(DateTimeOffset local) => new(DateTime.SpecifyKind(local.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);
    private static DateTimeOffset WallAsBody(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);
    private static string UserKey(string userName) => userName.Trim().ToUpperInvariant();

    // ------------------------------------------------------------------ classes

    public async Task<ClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        await _clock.EnsureAsync(ct);
        var now = _clock.Now;
        var today = DateOnly.FromDateTime(now.DateTime);
        var start = from ?? today;
        var end = to ?? (from.HasValue ? from.Value.AddDays(7) : today.AddDays(7));
        if (to == null && from != null) end = start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");

        var all = await FetchClassesAsync(start, end, null, shopperView: true, ct);
        var classes = all.Items
            .Where(c => IsAttendable(c, now))
            .Where(c => c.StartDateTime != null && DateOnly.FromDateTime(c.StartDateTime.Value.DateTime) >= start
                        && DateOnly.FromDateTime(c.StartDateTime.Value.DateTime) <= end)
            .OrderBy(c => c.StartDateTime)
            .Select(ToDto)
            .ToList();
        return new ClassListDto(classes, start, end, all.TotalResults, all.IsComplete);
    }

    private static bool IsAttendable(Class c, DateTimeOffset now) =>
        c.Id != null && c.StartDateTime != null && c.EndDateTime != null
        && c.Active != false && c.IsCanceled != true
        && c.EndDateTime.Value > now
        && (c.WebCapacity == null || c.WebCapacity > 0);

    private static bool IsFull(Class c) =>
        (c.MaxCapacity != null && c.TotalBooked >= c.MaxCapacity) ||
        (c.WebCapacity != null && c.WebCapacity > 0 && c.WebBooked >= c.WebCapacity);

    private static ClassDto ToDto(Class c)
    {
        var full = IsFull(c);
        int? left = c.WebCapacity != null && c.WebBooked != null ? Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value) : null;
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name, c.StartDateTime!.Value, c.EndDateTime!.Value,
            c.Location?.Id, c.Location?.Name, c.Staff?.Name, full, c.IsWaitlistAvailable == true, left);
    }

    private Task<PagedList<Class>> FetchClassesAsync(DateOnly start, DateOnly end, int? classId, bool shopperView,
        CancellationToken ct) =>
        _gw.WalkAsync<Class>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestStartDateTime = DayStart(start),
                RequestEndDateTime = DayStart(end),
                RequestClassIds = classId == null ? null : new[] { classId.Value },
                RequestHideCanceledClasses = shopperView ? true : null,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Classes?.Select(Localise).ToList(), r.PaginationResponse?.TotalResults);
        }, ct);

    /// <summary>The studio reports wall-clock times; give them the studio's offset.</summary>
    private Class Localise(Class c) => c with
    {
        StartDateTime = c.StartDateTime == null ? null : _clock.Local(c.StartDateTime.Value),
        EndDateTime = c.EndDateTime == null ? null : _clock.Local(c.EndDateTime.Value),
    };

    // ------------------------------------------------------------------ session times

    public async Task<SlotListDto> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId == null) throw new StudioException(400, "sessionTypeId is required.");
        if (from == null || to == null) throw new StudioException(400, "'from' and 'to' dates are required.");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber > MaxSlotRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");

        await _clock.EnsureAsync(ct);
        var type = await FindAppointmentTypeAsync(sessionTypeId.Value, ct);
        var grid = await _gw.WalkAsync<string>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.ActiveSessionTimes, r.PaginationResponse?.TotalResults);
        }, ct);

        var times = new List<TimeSpan>();
        foreach (var raw in grid.Items)
        {
            if (TimeSpan.TryParse(raw, out var t)) times.Add(new TimeSpan(t.Hours, t.Minutes, t.Seconds));
            else if (DateTimeOffset.TryParse(raw, out var dt)) times.Add(dt.TimeOfDay);
            else throw new StudioException(502, $"The studio returned a session time that could not be read: '{raw}'.");
        }
        times = times.Distinct().OrderBy(t => t).ToList();

        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
        var now = _clock.Now;
        var slots = new List<SlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var start = _clock.FromWall(day.ToDateTime(TimeOnly.MinValue) + t);
                if (start <= now) continue;
                slots.Add(new SlotDto(start, start + length));
            }
        }
        return new SlotListDto(type.Id!.Value, type.Name, slots, grid.IsComplete);
    }

    private async Task<SessionType> FindAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _gw.WalkAsync<SessionType>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        var type = types.Items.FirstOrDefault(t => t.Id == sessionTypeId && t.Type != null && t.Type.Is("Appointment"));
        if (type != null) return type;
        if (!types.IsComplete) throw new StudioException(503, "The studio's session types could not be read completely.");
        throw new StudioException(422, $"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
    }

    // ------------------------------------------------------------------ the shopper as a studio client

    private async Task<string> EnsureClientAsync(string userName, FirstBookingDetails details, CancellationToken ct)
    {
        var key = UserKey(userName);
        while (true)
        {
            var link = await _claims.GetLinkAsync(key);
            if (link?.State == StudioClientLink.Linked && link.MindbodyClientId != null) return link.MindbodyClientId;

            if (link != null)
            {
                // another request is creating the client: wait for it, then carry on with the client it made
                var waited = await WaitForLinkAsync(key, link, userName, ct);
                if (waited != null) return waited;
                continue;
            }

            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? (userName.Contains('@') ? userName : null);
            if (string.IsNullOrWhiteSpace(email))
                throw new StudioException(422, "Your account has no e-mail address, which the studio needs.");
            await ValidateFirstBookingAsync(details, ct);

            var mine = new StudioClientLink { UserKey = key, State = StudioClientLink.Pending, HomeLocationId = details.HomeLocationId!.Value };
            if (!await _claims.TryInsertAsync(mine)) continue;   // lost the race: loop and wait for the winner

            try
            {
                var clientId = await CreateClientAsync(email, details, ct);
                await _claims.UpdateLinkAsync(key, l => { l.State = StudioClientLink.Linked; l.MindbodyClientId = clientId; });
                _logger.LogInformation("Linked studio client {ClientId} to a shopper", clientId);
                return clientId;
            }
            catch (WriteOutcomeUnknownException)
            {
                var found = await FindClientByEmailAsync(email, ct);   // settle the unknown outcome by reading it back
                if (found != null)
                {
                    await _claims.UpdateLinkAsync(key, l => { l.State = StudioClientLink.Linked; l.MindbodyClientId = found; });
                    return found;
                }
                await _claims.DeleteLinkAsync(key);
                throw new StudioException(504, "The studio did not confirm your profile; please try again.");
            }
            catch (StudioException ex) when (ex.StatusCode is 409 or 422)
            {
                // the studio refuses to create what already exists: that client is the one we want
                var found = await FindClientByEmailAsync(email, ct);
                if (found != null)
                {
                    await _claims.UpdateLinkAsync(key, l => { l.State = StudioClientLink.Linked; l.MindbodyClientId = found; });
                    return found;
                }
                await _claims.DeleteLinkAsync(key);
                throw;
            }
            catch (Exception)
            {
                await _claims.DeleteLinkAsync(key);
                throw;
            }
        }
    }

    private async Task<string?> WaitForLinkAsync(string key, StudioClientLink first, string userName, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        while (true)
        {
            var link = await _claims.GetLinkAsync(key);
            if (link == null) return null;
            if (link.State == StudioClientLink.Linked && link.MindbodyClientId != null) return link.MindbodyClientId;
            if (DateTime.UtcNow - link.CreatedUtc > StalePending && DateTime.UtcNow - started > WaitStep)
            {
                // the creator vanished: settle from the studio's records
                var user = await _users.FindByNameAsync(userName);
                var email = user?.Email ?? userName;
                var found = await FindClientByEmailAsync(email, ct);
                if (found != null)
                {
                    await _claims.UpdateLinkAsync(key, l => { l.State = StudioClientLink.Linked; l.MindbodyClientId = found; });
                    return found;
                }
                await _claims.DeleteLinkAsync(key);
                return null;
            }
            await DelayInProgressAsync(ct);
        }
    }

    private static async Task DelayInProgressAsync(CancellationToken ct)
    {
        try { await Task.Delay(WaitStep, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new StudioException(409, "Your earlier identical request is still in progress; please try again shortly.");
        }
    }

    private async Task ValidateFirstBookingAsync(FirstBookingDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId == null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth == null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferralType)) missing.Add("referralType");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "dateOfBirth must be in the past.");

        await AssertLocationAsync(d.HomeLocationId!.Value, ct);

        var referral = await _gw.ReadAsync(t => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = Site, Authorization = t }, cancellationToken: ct), ct);
        var types = referral.ReferralTypes ?? new List<string>();
        var match = types.FirstOrDefault(t => string.Equals(t, d.ReferralType!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new StudioException(422, "referralType must be one of: " + string.Join(", ", types) + ".");
        d.ReferralType = match;

        var required = await _gw.ReadAsync(t => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        { SiteId = Site, Authorization = t }, cancellationToken: ct), ct);
        var known = new[] { "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "AddressLine2", "City", "State", "PostalCode",
            "MobilePhone", "HomeLocation", "ReferredBy", "HomePhone", "WorkPhone", "Country" };
        var unsupplied = (required.RequiredClientFields ?? new List<string>())
            .Where(f => !known.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unsupplied.Count > 0)
            throw new StudioException(422, "The studio requires details this app does not collect: " + string.Join(", ", unsupplied) + ".");
    }

    private async Task AssertLocationAsync(int locationId, CancellationToken ct)
    {
        var locations = await _gw.WalkAsync<Location>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = Site, Authorization = token, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (locations.Items.Any(l => l.Id == locationId)) return;
        if (!locations.IsComplete) throw new StudioException(503, "The studio's locations could not be read completely.");
        throw new StudioException(422, $"Location {locationId} is not one of the studio's locations.");
    }

    private async Task<string> CreateClientAsync(string email, FirstBookingDetails d, CancellationToken ct)
    {
        var local = email.Split('@')[0];
        var response = await _gw.WriteAsync(t => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            Body = new AddClientRequest
            {
                FirstName = local,
                LastName = "Shopper",
                Email = email,
                MobilePhone = d.MobilePhone!.Trim(),
                AddressLine1 = d.AddressLine1!.Trim(),
                City = d.City!.Trim(),
                State = d.State!.Trim(),
                PostalCode = d.PostalCode!.Trim(),
                BirthDate = WallAsBody(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue)),
                HomeLocation = new Location { Id = d.HomeLocationId },
                ReferredBy = d.ReferralType,
            }
        }, cancellationToken: ct), ct);
        var id = response.Client?.Id;
        if (string.IsNullOrEmpty(id) || (response.Status != null && !string.Equals(response.Status, "Success", StringComparison.OrdinalIgnoreCase)))
            throw new StudioException(502, "The studio did not finish creating your profile.");
        return id;
    }

    private async Task<string?> FindClientByEmailAsync(string email, CancellationToken ct)
    {
        var clients = await _gw.WalkAsync<ClientWithSuspensionInfo>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestSearchText = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, ct);
        return clients.Items.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    // ------------------------------------------------------------------ class bookings

    public async Task<BookingDto> BookClassAsync(string userName, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId == null) throw new StudioException(400, "classId is required.");
        await _clock.EnsureAsync(ct);
        var clientId = await EnsureClientAsync(userName, request, ct);
        var cls = await FindClassAsync(request.ClassId.Value, request.ClassDate, shopperView: true, ct);
        var now = _clock.Now;
        if (cls == null || !IsAttendable(cls, now))
            throw new StudioException(404, $"Class {request.ClassId} is not a class you can book.");
        return await BookClassCoreAsync(UserKey(userName), clientId, cls, request.JoinWaitlist == true, ct);
    }

    public async Task<BookingDto> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId == null) throw new StudioException(400, "classId is required.");
        await _clock.EnsureAsync(ct);
        string clientId;
        string userKey;
        if (!string.IsNullOrWhiteSpace(request.ShopperUserName))
        {
            userKey = UserKey(request.ShopperUserName);
            var link = await _claims.GetLinkAsync(userKey);
            if (link?.State != StudioClientLink.Linked || link.MindbodyClientId == null)
                throw new StudioException(422, "That shopper has no studio profile yet; they create it with their first booking.");
            clientId = link.MindbodyClientId;
        }
        else if (!string.IsNullOrWhiteSpace(request.ClientId))
        {
            clientId = request.ClientId.Trim();
            var found = await _gw.ReadAsync(t => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            { SiteId = Site, Authorization = t, RequestClientIDs = new[] { clientId } }, cancellationToken: ct), ct);
            if (found.Clients == null || found.Clients.All(c => c.Id != clientId))
                throw new StudioException(404, $"The studio has no client '{clientId}'.");
            userKey = "CLIENT:" + clientId;
        }
        else
        {
            throw new StudioException(400, "Give the shopper as shopperUserName or clientId.");
        }

        var cls = await FindClassAsync(request.ClassId.Value, request.ClassDate, shopperView: false, ct);
        if (cls == null) throw new StudioException(404, $"Class {request.ClassId} is not in the timetable.");
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        return await BookClassCoreAsync(userKey, clientId, cls, request.JoinWaitlist == true, ct);
    }

    private async Task<Class?> FindClassAsync(int classId, DateOnly? day, bool shopperView, CancellationToken ct)
    {
        DateOnly start, end;
        if (day != null) { start = end = day.Value; }
        else
        {
            var today = DateOnly.FromDateTime(_clock.Now.DateTime);
            start = shopperView ? today.AddDays(-1) : today.AddDays(-30);
            end = today.AddDays(shopperView ? 120 : 365);
        }
        var found = await FetchClassesAsync(start, end, classId, shopperView, ct);
        var cls = found.Items.FirstOrDefault(c => c.Id == classId);
        if (cls == null && !found.IsComplete)
            throw new StudioException(503, "The studio's timetable could not be read completely.");
        return cls;
    }

    private async Task<BookingDto> BookClassCoreAsync(string userKey, string clientId, Class cls, bool joinWaitlist, CancellationToken ct)
    {
        var key = $"class:{clientId}:{cls.Id}";
        while (true)
        {
            var claim = new StudioBookingClaim
            {
                ClaimKey = key,
                BookingId = Guid.NewGuid(),
                Kind = StudioBookingClaim.KindClass,
                UserKey = userKey,
                MindbodyClientId = clientId,
                TargetId = cls.Id!.Value,
                StartTime = cls.StartDateTime,
                EndTime = cls.EndDateTime,
            };
            if (await _claims.TryInsertAsync(claim))
                return await PerformClassBookingAsync(claim, cls, joinWaitlist, ct);

            var existing = await WaitSettledAsync(key, ct);
            if (existing != null) return ToBookingDto(existing);   // the same request again: the same booking
        }
    }

    private async Task<BookingDto> PerformClassBookingAsync(StudioBookingClaim claim, Class cls, bool joinWaitlist, CancellationToken ct)
    {
        var writing = false;
        try
        {
            var visits = await ReadScheduleAsync(claim.MindbodyClientId, cls.StartDateTime!.Value, ct);
            if (visits.Items.Any(v => v.ClassId == cls.Id && v.LateCancelled != true))
                throw new StudioException(409, "You are already booked into (or waitlisted for) this class.");

            var waitlist = false;
            if (IsFull(cls))
            {
                if (!joinWaitlist)
                    throw new StudioException(409, cls.IsWaitlistAvailable == true
                        ? "This class is full. Set joinWaitlist to true to join its waitlist."
                        : "This class is full and has no waitlist.");
                if (cls.IsWaitlistAvailable != true)
                    throw new StudioException(409, "This class is full and has no waitlist.");
                waitlist = true;
            }
            await _claims.UpdateClaimAsync(claim.ClaimKey, c => c.Waitlisted = waitlist);
            claim.Waitlisted = waitlist;

            writing = true;
            var response = await _gw.WriteAsync(t => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = Site,
                Authorization = t,
                Body = new AddClientToClassRequest
                {
                    ClientId = claim.MindbodyClientId,
                    ClassId = cls.Id!.Value,
                    Waitlist = waitlist,
                    SendEmail = false,
                }
            }, cancellationToken: ct), ct);
            writing = false;

            var visit = response.Visit;
            await _claims.UpdateClaimAsync(claim.ClaimKey, c =>
            {
                c.State = StudioBookingClaim.Settled;
                c.VisitId = visit?.WaitlistEntryId == null ? visit?.Id : null;
                c.WaitlistEntryId = visit?.WaitlistEntryId;
                c.Waitlisted = waitlist || visit?.WaitlistEntryId != null;
            });
            _logger.LogInformation("Booked client {ClientId} into class {ClassId} (booking {BookingId})", claim.MindbodyClientId, cls.Id, claim.BookingId);
            return ToBookingDto((await _claims.GetClaimAsync(claim.ClaimKey))!);
        }
        catch (WriteOutcomeUnknownException)
        {
            var outcome = await SettleClassAsync(claim, ct);
            if (outcome == Settlement.Settled) return ToBookingDto((await _claims.GetClaimAsync(claim.ClaimKey))!);
            throw NotSettled(outcome);
        }
        catch (Exception ex) when (ex is not StudioException || writing)
        {
            if (writing) { await _claims.UpdateClaimAsync(claim.ClaimKey, c => c.State = StudioBookingClaim.Unknown); throw; }
            await _claims.DeleteClaimAsync(claim.ClaimKey);
            throw;
        }
        catch (StudioException)
        {
            await _claims.DeleteClaimAsync(claim.ClaimKey);   // refused: release the claim
            throw;
        }
    }

    private enum Settlement { Settled, NotApplied, Unconfirmed }

    /// <summary>
    /// Re-reads the studio to learn whether a class booking whose answer was lost happened.
    /// The client's schedule (with waitlist entries) shows both a place and a waitlist entry.
    /// </summary>
    private async Task<Settlement> SettleClassAsync(StudioBookingClaim claim, CancellationToken ct)
    {
        try
        {
            var start = claim.StartTime ?? DateTimeOffset.UtcNow;
            var visits = await ReadScheduleAsync(claim.MindbodyClientId, start, ct);
            var visit = visits.Items.FirstOrDefault(v => v.ClassId == claim.TargetId && v.LateCancelled != true);
            if (visit != null)
            {
                var waitlistId = visit.WaitlistInfo?.WaitlistId;
                await _claims.UpdateClaimAsync(claim.ClaimKey, c =>
                {
                    c.State = StudioBookingClaim.Settled;
                    c.WaitlistEntryId = waitlistId;
                    c.Waitlisted = waitlistId != null;
                    c.VisitId = waitlistId == null && visit.Id > 0 ? visit.Id : null;
                });
                return Settlement.Settled;
            }
            if (!visits.IsComplete)
            {
                await _claims.UpdateClaimAsync(claim.ClaimKey, c => c.State = StudioBookingClaim.Unknown);
                return Settlement.Unconfirmed;
            }
            await _claims.DeleteClaimAsync(claim.ClaimKey);   // verified: the studio never booked it
            return Settlement.NotApplied;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not settle booking {BookingId}; left as unknown", claim.BookingId);
            await _claims.UpdateClaimAsync(claim.ClaimKey, c => c.State = StudioBookingClaim.Unknown);
            return Settlement.Unconfirmed;
        }
    }

    private static StudioException NotSettled(Settlement outcome) => outcome == Settlement.NotApplied
        ? new StudioException(504, "The studio did not confirm the booking; nothing was booked, please try again.")
        : new StudioException(409, "The studio has not yet confirmed this booking; repeat the request shortly to see its result.");

    private Task<PagedList<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateTimeOffset day, CancellationToken ct)
    {
        var d = DayStart(DateOnly.FromDateTime(day.DateTime));
        return _gw.WalkAsync<VisitWithWaitlistInfo>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = d,
                RequestEndDate = d,
                RequestIncludeWaitlistEntries = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
    }

    /// <summary>Waits for another request's claim to settle. Null when that claim was released.</summary>
    private async Task<StudioBookingClaim?> WaitSettledAsync(string key, CancellationToken ct)
    {
        while (true)
        {
            var row = await _claims.GetClaimAsync(key);
            if (row == null) return null;
            if (row.State == StudioBookingClaim.Settled) return row;
            var stale = row.State == StudioBookingClaim.Pending && DateTime.UtcNow - row.CreatedUtc > StalePending;
            if (row.State == StudioBookingClaim.Unknown || stale)
            {
                var settled = row.Kind == StudioBookingClaim.KindClass
                    ? await SettleClassAsync(row, ct)
                    : await SettleAppointmentAsync(row, ct);
                if (settled == Settlement.Settled) continue;
                if ((await _claims.GetClaimAsync(key)) == null) return null;
            }
            await DelayInProgressAsync(ct);
        }
    }

    private static BookingDto ToBookingDto(StudioBookingClaim c) => new(
        c.BookingId, c.Kind, c.Waitlisted ? "waitlisted" : "booked",
        c.Kind == StudioBookingClaim.KindClass ? c.TargetId : null,
        c.Kind == StudioBookingClaim.KindAppointment ? c.TargetId : null,
        c.StartTime, c.EndTime);

    // ------------------------------------------------------------------ appointment bookings

    public async Task<BookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId == null) throw new StudioException(400, "sessionTypeId is required.");
        if (request.LocationId == null) throw new StudioException(400, "locationId is required.");
        if (request.StartTime == null) throw new StudioException(400, "startTime is required.");

        await _clock.EnsureAsync(ct);
        var clientId = await EnsureClientAsync(userName, request, ct);
        var type = await FindAppointmentTypeAsync(request.SessionTypeId.Value, ct);
        await AssertLocationAsync(request.LocationId.Value, ct);

        var now = _clock.Now;
        var start = TimeZoneInfo.ConvertTime(request.StartTime.Value, _clock.Zone);   // the studio's local time
        if (start <= now) throw new StudioException(409, "That time has already passed.");
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        // the requested time must be one the studio can actually offer (a trainer free then)
        var day = DateOnly.FromDateTime(start.DateTime);
        var wall = start.DateTime;
        var items = await _gw.WalkAsync<Availability>(async (token, limit, off) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestSessionTypeIds = new[] { type.Id!.Value },
                RequestLocationIds = new[] { request.LocationId.Value },
                RequestStaffIds = request.StaffId == null ? null : new[] { request.StaffId.Value },
                RequestStartDate = DayStart(day),
                RequestEndDate = DayStart(day),
                RequestIncludeResourceAvailability = type.ResourceRequired == true ? true : null,
                RequestLimit = limit,
                RequestOffset = off,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);
        var offered = items.Items.FirstOrDefault(a => a.StartDateTime != null
            && a.StartDateTime.Value.DateTime <= wall
            && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        if (offered == null)
        {
            if (!items.IsComplete) throw new StudioException(503, "The studio's availability could not be read completely.");
            throw new StudioException(409, "No trainer is free at that time for this session.");
        }
        var staffId = request.StaffId ?? offered.Staff?.Id;
        var resourceId = offered.ResourceAvailabilities?.FirstOrDefault()?.ResourceId;

        var key = $"appt:{clientId}:{type.Id}:{start.UtcTicks}";
        while (true)
        {
            var claim = new StudioBookingClaim
            {
                ClaimKey = key,
                BookingId = Guid.NewGuid(),
                Kind = StudioBookingClaim.KindAppointment,
                UserKey = UserKey(userName),
                MindbodyClientId = clientId,
                TargetId = type.Id!.Value,
                StartTime = start,
                EndTime = start + length,
            };
            if (!await _claims.TryInsertAsync(claim))
            {
                var existing = await WaitSettledAsync(key, ct);
                if (existing != null) return ToBookingDto(existing);
                continue;
            }

            var writing = false;
            try
            {
                writing = true;
                var response = await _gw.WriteAsync(t => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = Site,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = request.LocationId.Value,
                        SessionTypeId = type.Id!.Value,
                        StaffId = staffId,
                        StartDateTime = WallAsBody(start),
                        EndDateTime = WallAsBody(start + length),
                        ResourceIds = resourceId == null ? null : new[] { resourceId.Value },
                        PartnerExternalId = claim.BookingId.ToString("N"),
                        ApplyPayment = false,
                        SendEmail = false,
                    }
                }, cancellationToken: ct), ct);
                writing = false;
                var appointmentId = response.Appointment?.Id;
                await _claims.UpdateClaimAsync(key, c => { c.State = StudioBookingClaim.Settled; c.AppointmentId = appointmentId; });
                _logger.LogInformation("Booked appointment {AppointmentId} (booking {BookingId})", appointmentId, claim.BookingId);
                return ToBookingDto((await _claims.GetClaimAsync(key))!);
            }
            catch (WriteOutcomeUnknownException)
            {
                var outcome = await SettleAppointmentAsync(claim, ct);
                if (outcome == Settlement.Settled) return ToBookingDto((await _claims.GetClaimAsync(key))!);
                throw NotSettled(outcome);
            }
            catch (Exception ex) when (ex is not StudioException || writing)
            {
                if (writing) await _claims.UpdateClaimAsync(key, c => c.State = StudioBookingClaim.Unknown);
                else await _claims.DeleteClaimAsync(key);
                throw;
            }
            catch (StudioException)
            {
                await _claims.DeleteClaimAsync(key);
                throw;
            }
        }
    }

    private async Task<Settlement> SettleAppointmentAsync(StudioBookingClaim claim, CancellationToken ct)
    {
        try
        {
            var start = claim.StartTime ?? DateTimeOffset.UtcNow;
            var day = DayStart(DateOnly.FromDateTime(start.DateTime));
            var appts = await _gw.WalkAsync<Appointment>(async (token, limit, offset) =>
            {
                var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = Site,
                    Authorization = token,
                    RequestClientId = claim.MindbodyClientId,
                    RequestStartDate = day.AddDays(-1),
                    RequestEndDate = day.AddDays(1),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            }, ct);
            var wall = (claim.StartTime ?? DateTimeOffset.UtcNow).DateTime;
            var mine = appts.Items.FirstOrDefault(a => a.PartnerExternalId == claim.BookingId.ToString("N"))
                ?? appts.Items.FirstOrDefault(a => a.SessionTypeId == claim.TargetId && a.StartDateTime != null
                    && a.StartDateTime.Value.DateTime == wall
                    && !(a.Status != null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"))));   // the listing omits the partner reference
            if (mine != null)
            {
                await _claims.UpdateClaimAsync(claim.ClaimKey, c => { c.State = StudioBookingClaim.Settled; c.AppointmentId = mine.Id; });
                return Settlement.Settled;
            }
            if (!appts.IsComplete)
            {
                await _claims.UpdateClaimAsync(claim.ClaimKey, c => c.State = StudioBookingClaim.Unknown);
                return Settlement.Unconfirmed;
            }
            await _claims.DeleteClaimAsync(claim.ClaimKey);
            return Settlement.NotApplied;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not settle appointment booking {BookingId}; left as unknown", claim.BookingId);
            await _claims.UpdateClaimAsync(claim.ClaimKey, c => c.State = StudioBookingClaim.Unknown);
            return Settlement.Unconfirmed;
        }
    }

    // ------------------------------------------------------------------ cancel

    public Task<CancelDto> CancelClassBookingAsync(string userName, Guid bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBookingClaim.KindClass, ct);

    public Task<CancelDto> CancelAppointmentBookingAsync(string userName, Guid bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBookingClaim.KindAppointment, ct);

    private async Task<CancelDto> CancelAsync(string userName, Guid bookingId, string kind, CancellationToken ct)
    {
        await _clock.EnsureAsync(ct);
        var booking = await _claims.FindBookingAsync(bookingId, UserKey(userName));
        if (booking == null || booking.Kind != kind)
            throw new StudioException(404, "No such booking.");   // also for someone else's booking
        if (booking.State == StudioBookingClaim.Cancelled) return new CancelDto(bookingId, "cancelled");

        var cancelKey = "cancel:" + bookingId.ToString("N");
        while (true)
        {
            var mine = new StudioBookingClaim
            {
                ClaimKey = cancelKey, BookingId = bookingId, Kind = StudioBookingClaim.KindCancel,
                UserKey = booking.UserKey, MindbodyClientId = booking.MindbodyClientId,
            };
            if (await _claims.TryInsertAsync(mine))
            {
                try
                {
                    // the booking may still be settling from an unknown outcome
                    if (booking.State != StudioBookingClaim.Settled)
                    {
                        var settled = await WaitSettledAsync(booking.ClaimKey, ct);
                        if (settled == null) throw new StudioException(404, "No such booking.");
                        booking = settled;
                    }
                    await PerformCancelAsync(booking, ct);
                    await _claims.ArchiveCancelledAsync(booking);
                    await _claims.UpdateClaimAsync(cancelKey, c => c.State = StudioBookingClaim.Settled);
                    _logger.LogInformation("Cancelled booking {BookingId}", bookingId);
                    return new CancelDto(bookingId, "cancelled");
                }
                catch (Exception)
                {
                    await _claims.DeleteClaimAsync(cancelKey);   // refused or failed: release
                    throw;
                }
            }

            // the same cancel is already under way: wait for it, and answer with its result
            while (true)
            {
                var row = await _claims.GetClaimAsync(cancelKey);
                if (row == null) break;               // the first one failed: take over
                if (row.State == StudioBookingClaim.Settled) return new CancelDto(bookingId, "cancelled");
                await DelayInProgressAsync(ct);
            }
            var again = await _claims.FindBookingAsync(bookingId, UserKey(userName));
            if (again == null || again.State == StudioBookingClaim.Cancelled) return new CancelDto(bookingId, "cancelled");
            booking = again;
        }
    }

    private async Task PerformCancelAsync(StudioBookingClaim booking, CancellationToken ct)
    {
        if (booking.Kind == StudioBookingClaim.KindClass)
        {
            try
            {
                if (booking.Waitlisted && booking.WaitlistEntryId != null)
                {
                    await _gw.WriteAsync(t => _gw.Client.ClassApi.RemoveFromWaitlist2(new RemoveFromWaitlist2Request
                    {
                        SiteId = Site, Authorization = t, RequestWaitlistEntryIds = new[] { booking.WaitlistEntryId.Value }
                    }, cancellationToken: ct), ct);
                }
                else
                {
                    await _gw.WriteAsync(t => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = Site,
                        Authorization = t,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClientId = booking.MindbodyClientId,
                            ClassId = booking.TargetId,
                            VisitId = booking.VisitId == null ? null : (int)booking.VisitId.Value,
                            SendEmail = false,
                        }
                    }, cancellationToken: ct), ct);
                }
            }
            catch (WriteOutcomeUnknownException)
            {
                // settle by reading back: is the client still in the class?
                var visits = await ReadScheduleAsync(booking.MindbodyClientId, booking.StartTime ?? DateTimeOffset.UtcNow, ct);
                var still = visits.Items.Any(v => v.ClassId == booking.TargetId && v.LateCancelled != true);
                if (still || !visits.IsComplete)
                    throw new StudioException(504, "The studio did not confirm the cancellation; please try again.");
            }
            return;
        }

        // appointment: read its state first, then cancel it if it can still be cancelled
        var (present, status) = await ReadAppointmentStatusAsync(booking, ct);
        // the studio drops a cancelled appointment from its listings: gone means already cancelled
        if (!present || (status != null && (status.Is("Cancelled") || status.Is("LateCancelled")))) return;
        if (status != null && (status.Is("Completed") || status.Is("NoShow") || status.Is("Arrived")))
            throw new StudioException(409, "That appointment has already taken place and cannot be cancelled.");
        try
        {
            await _gw.WriteAsync(t => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = Site,
                Authorization = t,
                Body = new UpdateAppointmentRequest { AppointmentId = booking.AppointmentId ?? 0, Execute = "cancel" }
            }, cancellationToken: ct), ct);
        }
        catch (WriteOutcomeUnknownException)
        {
            var (stillThere, after) = await ReadAppointmentStatusAsync(booking, ct);
            if (stillThere && !(after != null && (after.Is("Cancelled") || after.Is("LateCancelled"))))
                throw new StudioException(504, "The studio did not confirm the cancellation; please try again.");
        }
    }

    private async Task<(bool Present, MindbodyPublicApi.Models.Enums.Status? Status)> ReadAppointmentStatusAsync(StudioBookingClaim booking, CancellationToken ct)
    {
        if (booking.AppointmentId == null) throw new StudioException(409, "That booking has no confirmed appointment yet.");
        var start = DayStart(DateOnly.FromDateTime((booking.StartTime ?? DateTimeOffset.UtcNow).DateTime));
        var r = await _gw.ReadAsync(t => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            RequestAppointmentIds = new[] { (int)booking.AppointmentId.Value },
            RequestClientId = booking.MindbodyClientId,
            RequestStartDate = start.AddDays(-1),
            RequestEndDate = start.AddDays(1),
        }, cancellationToken: ct), ct);
        var found = r.Appointments?.FirstOrDefault(a => a.Id == booking.AppointmentId);
        return (found != null, found?.Status);
    }

    // ------------------------------------------------------------------ trainers

    public async Task<TrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _gw.WalkAsync<Staff>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);
        var trainers = staff.Items
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new TrainerListDto(trainers, staff.TotalResults, staff.IsComplete);
    }
}
