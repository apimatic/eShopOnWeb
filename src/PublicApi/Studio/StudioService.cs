using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio features on top of Mindbody. Every duplicate-able write follows claim -> SDK call -> record the result:
/// the claim is an insert-or-fail row in the catalog database (primary key = the intent), a repeated request waits
/// for the first one's recorded result and returns it as its own success.
/// </summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private static readonly TimeSpan PendingStaleAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _mb;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, MindbodyGateway mb, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _db = db;
        _mb = mb;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------------------------------------- times

    /// <summary>Mindbody returns class and availability times as site-local wall clock text with no offset.</summary>
    private static DateTimeOffset FromSiteWall(DateTimeOffset parsed, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
        return ToSiteOffset(wall, zone);
    }

    private static DateTimeOffset ToSiteOffset(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTime SiteWall(DateTimeOffset instant, TimeZoneInfo zone)
        => DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, zone).DateTime, DateTimeKind.Unspecified);

    private static DateOnly SiteToday(TimeZoneInfo zone) => DateOnly.FromDateTime(SiteWall(DateTimeOffset.UtcNow, zone));

    // ------------------------------------------------------------------------------------------------- 1. classes

    public async Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = SiteToday(zone);
        var start = from ?? today;
        var end = to ?? (from.HasValue ? from.Value : today.AddDays(7));
        if (to == null && from == null) end = today.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > 31) throw new StudioException(400, "A class range may cover at most 32 days.");

        var classes = await FetchClassesAsync(start, end, null, ct);
        var nowWall = SiteWall(DateTimeOffset.UtcNow, zone);
        var result = new List<StudioClassDto>();
        foreach (var c in classes.Items)
        {
            if (!IsAttendable(c, zone, nowWall)) continue;
            result.Add(ToDto(c, zone));
        }
        return new StudioClassListDto
        {
            Classes = result.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList(),
            Truncated = classes.Truncated,
        };
    }

    private static bool IsAttendable(Class c, TimeZoneInfo zone, DateTime nowWall)
    {
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) return false;
        if (c.IsCanceled == true) return false;
        if (c.Active == false) return false;
        // A class that has already started can no longer be joined.
        if (c.StartDateTime.Value.DateTime <= nowWall) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = FromSiteWall(c.StartDateTime!.Value, zone),
        EndTime = FromSiteWall(c.EndDateTime!.Value, zone),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null,
        IsWaitlistAvailable = c.IsWaitlistAvailable == true,
    };

    private async Task<(List<Class> Items, bool Truncated)> FetchClassesAsync(DateOnly start, DateOnly end, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var items = new List<Class>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var off = offset;
            var resp = await _mb.Read(() => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                RequestStartDateTime = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RequestEndDateTime = new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClassIds = ids,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, null, ct), "listing classes");
            var got = resp.Classes ?? new List<Class>();
            items.AddRange(got);
            offset += PageSize;
            var total = resp.PaginationResponse?.TotalResults;
            if (got.Count == 0 || total == null || offset >= total) return (items, false);
        }
        return (items, true);
    }

    // ------------------------------------------------------------------------------------------------- 2. slots

    public async Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > 92) throw new StudioException(400, "A slot range may cover at most 93 days.");
        var zone = await _mb.GetSiteZoneAsync(ct);
        var type = await FindSessionTypeAsync(sessionTypeId, ct);
        var starts = await GetSessionStartTimesAsync(sessionTypeId, ct);
        var length = SessionLength(type, starts);

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in starts)
            {
                var wall = day.ToDateTime(t);
                if (zone.IsInvalidTime(wall)) continue; // the hour skipped by a daylight-saving change
                var start = ToSiteOffset(wall, zone);
                slots.Add(new StudioSlotDto { StartTime = start, EndTime = start.AddMinutes(length) });
            }
        }
        return new StudioSlotListDto { SessionTypeId = sessionTypeId, Slots = slots };
    }

    private static int SessionLength(SessionType type, IReadOnlyList<TimeOnly> starts)
    {
        if (type.DefaultTimeLength is > 0) return type.DefaultTimeLength.Value;
        // The studio sets no default length: a session runs for one step of its scheduling grid.
        if (starts.Count >= 2)
        {
            var step = (int)(starts[1] - starts[0]).TotalMinutes;
            if (step > 0) return step;
        }
        return 60;
    }

    private async Task<SessionType> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var off = offset;
            var resp = await _mb.Read(() => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, null, ct), "listing session types");
            var got = resp.SessionTypes ?? new List<SessionType>();
            var hit = got.FirstOrDefault(s => s.Id == sessionTypeId);
            if (hit != null) return hit;
            offset += PageSize;
            var total = resp.PaginationResponse?.TotalResults;
            if (got.Count == 0 || total == null || offset >= total)
                throw new StudioException(404, $"There is no session type {sessionTypeId} at the studio.");
        }
        throw new StudioException(503, "The studio's session types could not be read completely.");
    }

    private async Task<IReadOnlyList<TimeOnly>> GetSessionStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var resp = await _mb.Read(() => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId,
            RequestSessionTypeIds = new[] { sessionTypeId },
        }, null, ct), "reading session times");
        var forType = resp.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        var raw = forType?.ActiveSessionTimes ?? new List<string>();
        var times = new SortedSet<TimeOnly>();
        foreach (var r in raw)
        {
            if (DateTimeOffset.TryParse(r, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dto))
                times.Add(TimeOnly.FromDateTime(dto.DateTime));
            else if (TimeOnly.TryParse(r, System.Globalization.CultureInfo.InvariantCulture, out var t))
                times.Add(t);
        }
        if (raw.Count > 0 && times.Count == 0)
            throw new StudioException(503, "The studio's session times could not be read.");
        return times.ToList();
    }

    // ------------------------------------------------------------------------------------------------- client

    private static string NewIdFor(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.ToLowerInvariant()));
        return "es" + Convert.ToHexString(hash).Substring(0, 20).ToLowerInvariant();
    }

    /// <summary>Returns the Mindbody client id of the shopper, creating the studio client once (first booking).</summary>
    private async Task<string> EnsureClientAsync(string userName, StudioNewClientDetails? details, bool mayCreate, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (existing is { Status: StudioClientStatus.Ready, MindbodyClientId: not null })
                return existing.MindbodyClientId;

            if (existing != null)
            {
                // Someone else is creating the client: wait for their result.
                if (DateTime.UtcNow - existing.CreatedUtc > PendingStaleAfter)
                {
                    await SettleStaleClientAsync(existing, ct);
                    continue;
                }
                await Task.Delay(PollInterval, ct);
                continue;
            }

            if (!mayCreate)
                throw new StudioException(422, $"'{userName}' is not a studio client yet; they must make their first booking themselves.");
            var validated = await ValidateNewClientAsync(userName, details, ct);

            var row = new StudioClient
            {
                UserName = userName,
                NewId = NewIdFor(userName),
                HomeLocationId = validated.HomeLocationId,
                Status = StudioClientStatus.Pending,
                CreatedUtc = DateTime.UtcNow,
            };
            _db.StudioClients.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);                       // the claim
            }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;           // lost the race: wait for the winner
                continue;
            }

            try
            {
                var id = await CreateMindbodyClientAsync(validated, row.NewId!, ct);   // the SDK call
                row.MindbodyClientId = id;                                          // record the result on the claim
                row.Status = StudioClientStatus.Ready;
                await _db.SaveChangesAsync(CancellationToken.None);
                return id;
            }
            catch (StudioUnknownOutcomeException ex)
            {
                // The connection failed after the studio may have created the client: settle by re-reading.
                var found = await TryFindClientAsync(row.NewId!, ct);
                if (found != null)
                {
                    row.MindbodyClientId = found;
                    row.Status = StudioClientStatus.Ready;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return found;
                }
                _logger.LogWarning(ex, "Studio client creation for {User} has an unknown outcome; left pending for settlement", userName);
                throw;
            }
            catch (StudioException)
            {
                await ReleaseClientClaimAsync(row);
                throw;
            }
        }
    }

    private async Task ReleaseClientClaimAsync(StudioClient row)
    {
        try
        {
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release the studio client claim for {User}", row.UserName);
        }
    }

    private async Task SettleStaleClientAsync(StudioClient stale, CancellationToken ct)
    {
        var found = await TryFindClientAsync(stale.NewId!, ct);
        var tracked = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == stale.UserName, ct);
        if (tracked == null) return;
        if (found != null)
        {
            tracked.MindbodyClientId = found;
            tracked.Status = StudioClientStatus.Ready;
        }
        else
        {
            _db.StudioClients.Remove(tracked);   // nothing was created: free the claim
        }
        await _db.SaveChangesAsync(ct);
        _db.Entry(tracked).State = EntityState.Detached;
    }

    private async Task<string?> TryFindClientAsync(string newId, CancellationToken ct)
    {
        var resp = await _mb.WithStaffToken(t => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = t,
            RequestClientIDs = new[] { newId },
            RequestIncludeInactive = true,
        }, null, ct), ct, "looking up the studio client");
        return resp.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private sealed record ValidatedClient(string UserName, string Email, StudioNewClientDetails Details, int HomeLocationId);

    private async Task<ValidatedClient> ValidateNewClientAsync(string userName, StudioNewClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, bool ok) { if (!ok) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(d?.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d?.LastName));
        Need("homeLocationId", d?.HomeLocationId is > 0);
        Need("addressLine1", !string.IsNullOrWhiteSpace(d?.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d?.City));
        Need("state", !string.IsNullOrWhiteSpace(d?.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d?.PostalCode));
        Need("dateOfBirth", d?.DateOfBirth != null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d?.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d?.ReferredBy));
        if (missing.Count > 0)
            throw new StudioException(400, "A first booking needs the new-client details; missing: " + string.Join(", ", missing) + ".");
        if (d!.DateOfBirth!.Value.Date >= DateTime.UtcNow.Date)
            throw new StudioException(400, "dateOfBirth must be in the past.");

        var user = await _users.FindByNameAsync(userName);
        if (user == null || string.IsNullOrWhiteSpace(user.Email))
            throw new StudioException(422, "Your account has no email address, which the studio requires.");

        // the home location must be one of the studio's locations
        var homeId = d.HomeLocationId!.Value;
        var locations = await ReadAllAsync(
            (limit, offset) => _mb.Read(() => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId, RequestLimit = limit, RequestOffset = offset,
            }, null, ct), "listing locations").ContinueWith(t => (t.Result.Locations ?? new List<Location>(), t.Result.PaginationResponse?.TotalResults), ct),
            "locations");
        if (!locations.Any(l => l.Id == homeId))
            throw new StudioException(422, $"{homeId} is not one of the studio's locations.");

        // how they heard of the studio must be a referral type the studio offers
        var referral = await _mb.Read(() => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _mb.SiteId,
        }, null, ct), "listing referral types");
        var offered = referral.ReferralTypes ?? new List<string>();
        var match = offered.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new StudioException(422, "referredBy must be one of: " + string.Join(", ", offered) + ".");
        d.ReferredBy = match;
        return new ValidatedClient(userName, user.Email!, d, homeId);
    }

    private async Task<List<T>> ReadAllAsync<T>(Func<int, int, Task<(List<T> Items, int? Total)>> page, string what)
    {
        var all = new List<T>();
        var offset = 0;
        for (var i = 0; i < MaxPages; i++)
        {
            var (items, total) = await page(PageSize, offset);
            all.AddRange(items);
            offset += PageSize;
            if (items.Count == 0 || total == null || offset >= total) return all;
        }
        throw new StudioException(503, $"The studio's {what} could not be read completely.");
    }

    private async Task<string> CreateMindbodyClientAsync(ValidatedClient v, string newId, CancellationToken ct)
    {
        var d = v.Details;
        AddClientResponse resp;
        try
        {
            resp = await _mb.WithStaffToken(t => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                Body = new AddClientRequest
                {
                    FirstName = d.FirstName!.Trim(),
                    LastName = d.LastName!.Trim(),
                    NewId = newId,
                    Email = v.Email,
                    AddressLine1 = d.AddressLine1!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(DateTime.SpecifyKind(d.DateOfBirth!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = d.ReferredBy,
                    HomeLocation = new Location { Id = v.HomeLocationId },
                },
            }, MindbodyGatewayOptions.NoRetry, ct), ct, "creating the studio client");
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException)
        {
            // The studio may already hold the record from an earlier attempt: re-read by the id we sent.
            var found = await TryFindClientAsync(newId, ct);
            if (found != null) return found;
            throw;
        }
        var id = resp.Client?.Id;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioUnknownOutcomeException("The studio answered without a client.", new InvalidOperationException("AddClient returned no client"));
        if (!string.Equals(resp.Status, "Success", StringComparison.OrdinalIgnoreCase))
            _logger.LogWarning("Studio created client for {User} with status {Status}", v.UserName, resp.Status);
        return id;
    }

    // ------------------------------------------------------------------------------------------------- 3. book

    public async Task<StudioBookingDto> BookClassAsync(string owner, BookClassRequest req, bool admin, CancellationToken ct)
    {
        if (req.ClassId is null or <= 0) throw new StudioException(400, "classId is required.");
        var classId = req.ClassId.Value;
        var zone = await _mb.GetSiteZoneAsync(ct);

        // the class must be one this app offers (shopper) / one in the timetable (admin)
        var today = SiteToday(zone);
        var found = await FetchClassesAsync(today, today.AddDays(365), new[] { classId }, ct);
        var cls = found.Items.FirstOrDefault(c => c.Id == classId);
        if (cls == null || cls.IsCanceled == true || cls.StartDateTime == null || cls.EndDateTime == null)
            throw new StudioException(404, $"There is no class {classId} in the timetable.");
        var nowWall = SiteWall(DateTimeOffset.UtcNow, zone);
        if (!admin && !IsAttendable(cls, zone, nowWall))
            throw new StudioException(422, $"Class {classId} cannot be attended.");
        if (admin && cls.StartDateTime.Value.DateTime <= nowWall)
            throw new StudioException(422, $"Class {classId} has already started.");

        var clientId = await EnsureClientAsync(owner, req, mayCreate: !admin, ct);

        var key = $"class:{owner.ToLowerInvariant()}:{classId}";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var claim = await TryClaimAsync(key, owner, StudioBookingKind.Class, clientId, ct);
            if (claim.Booking == null)
            {
                var outcome = await AwaitBookingAsync(claim.ExistingBookingId!, ct);
                if (outcome != null) return ToBookingDto(outcome, zone);
                continue; // the first request's claim was released: proceed ourselves
            }

            var booking = claim.Booking;
            booking.ClassId = classId;
            booking.StartTime = FromSiteWall(cls.StartDateTime.Value, zone);
            booking.EndTime = FromSiteWall(cls.EndDateTime.Value, zone);
            try
            {
                var resp = await _mb.WithStaffToken(t => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                }, MindbodyGatewayOptions.NoRetry, ct), ct, "booking the class");
                var visit = resp.Visit;
                booking.VisitId = visit?.Id;
                booking.Waitlisted = visit?.Id == null;
                booking.Status = StudioBookingStatus.Booked;
                await SaveFinalAsync();
                return ToBookingDto(booking, zone);
            }
            catch (StudioUnknownOutcomeException ex)
            {
                var visitId = await TryFindClassVisitAsync(clientId, classId, cls, zone, ct);
                if (visitId.Found)
                {
                    booking.VisitId = visitId.VisitId;
                    booking.Status = StudioBookingStatus.Booked;
                    await SaveFinalAsync();
                    return ToBookingDto(booking, zone);
                }
                if (visitId.Settled)
                {
                    await ReleaseBookingAsync(booking, key);
                    throw new StudioException(503, "The studio did not book the class; please try again.", ex);
                }
                _logger.LogWarning(ex, "Booking {Id} has an unknown outcome; left pending for settlement", booking.Id);
                throw;
            }
            catch (StudioException)
            {
                await ReleaseBookingAsync(booking, key);
                throw;
            }
        }
    }

    private async Task<(bool Settled, bool Found, long? VisitId)> TryFindClassVisitAsync(string clientId, int classId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var day = new DateTimeOffset(cls.StartDateTime!.Value.DateTime.Date, TimeSpan.Zero);
            var resp = await _mb.WithStaffToken(t => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = day,
                RequestEndDate = day.AddDays(1),
                RequestLimit = PageSize,
            }, null, ct), ct, "settling the class booking");
            var visit = resp.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
            return (true, visit != null, visit?.Id);
        }
        catch (StudioException)
        {
            return (false, false, null);
        }
    }

    public async Task<StudioBookingDto> BookAppointmentAsync(string owner, BookAppointmentRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId is null or <= 0) throw new StudioException(400, "sessionTypeId is required.");
        if (req.LocationId is null or <= 0) throw new StudioException(400, "locationId is required.");
        if (req.StaffId is null) throw new StudioException(400, "staffId is required.");
        if (req.StartTime is null) throw new StudioException(400, "startTime is required (an ISO-8601 date-time with its UTC offset).");
        var zone = await _mb.GetSiteZoneAsync(ct);
        var typeId = req.SessionTypeId.Value;
        var locationId = req.LocationId.Value;
        var staffId = req.StaffId.Value;
        var startWall = SiteWall(req.StartTime.Value, zone);
        if (startWall <= SiteWall(DateTimeOffset.UtcNow, zone)) throw new StudioException(422, "startTime must be in the future.");
        var start = ToSiteOffset(startWall, zone);

        var type = await FindSessionTypeAsync(typeId, ct);
        var starts = await GetSessionStartTimesAsync(typeId, ct);
        if (!starts.Contains(TimeOnly.FromDateTime(startWall)))
            throw new StudioException(422, "startTime is not one of the times a session of this type can start.");

        // a trainer must actually be free and bookable then
        var day = new DateTimeOffset(startWall.Date, TimeSpan.Zero);
        var bookable = await _mb.WithStaffToken(t => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = t,
            RequestSessionTypeIds = new[] { typeId },
            RequestLocationIds = new[] { locationId },
            RequestStaffIds = new[] { staffId },
            RequestStartDate = day,
            RequestEndDate = day,
            RequestLimit = PageSize,
        }, null, ct), ct, "checking availability");
        var total = bookable.Availabilities?.Count ?? 0;
        var free = bookable.Availabilities?.Any(a =>
            a.StartDateTime != null && a.EndDateTime != null &&
            a.StartDateTime.Value.DateTime <= startWall &&
            (a.BookableEndDateTime ?? a.EndDateTime).Value.DateTime >= startWall) == true;
        if (!free) throw new StudioException(422, "That trainer is not available to start a session of this type then.");

        var clientId = await EnsureClientAsync(owner, req, mayCreate: true, ct);
        var key = $"appt:{owner.ToLowerInvariant()}:{typeId}:{locationId}:{staffId}:{start.UtcTicks}";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var claim = await TryClaimAsync(key, owner, StudioBookingKind.Appointment, clientId, ct);
            if (claim.Booking == null)
            {
                var outcome = await AwaitBookingAsync(claim.ExistingBookingId!, ct);
                if (outcome != null) return ToBookingDto(outcome, zone);
                continue;
            }
            var booking = claim.Booking;
            booking.StartTime = start;
            try
            {
                var resp = await _mb.WithStaffToken(t => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = typeId,
                        StaffId = staffId,
                        StartDateTime = new DateTimeOffset(startWall, TimeSpan.Zero),
                        PartnerExternalId = booking.Id,
                        SendEmail = false,
                    },
                }, MindbodyGatewayOptions.NoRetry, ct), ct, "booking the session");
                var appt = resp.Appointment;
                booking.AppointmentId = appt?.Id;
                booking.EndTime = appt?.EndDateTime != null ? FromSiteWall(appt.EndDateTime.Value, zone) : start.AddMinutes(SessionLength(type, starts));
                booking.Status = StudioBookingStatus.Booked;
                await SaveFinalAsync();
                return ToBookingDto(booking, zone);
            }
            catch (StudioUnknownOutcomeException ex)
            {
                var found = await TryFindAppointmentAsync(clientId, booking.Id, startWall, ct);
                if (found.Found)
                {
                    booking.AppointmentId = found.AppointmentId;
                    booking.EndTime = start.AddMinutes(SessionLength(type, starts));
                    booking.Status = StudioBookingStatus.Booked;
                    await SaveFinalAsync();
                    return ToBookingDto(booking, zone);
                }
                if (found.Settled)
                {
                    await ReleaseBookingAsync(booking, key);
                    throw new StudioException(503, "The studio did not book the session; please try again.", ex);
                }
                _logger.LogWarning(ex, "Booking {Id} has an unknown outcome; left pending for settlement", booking.Id);
                throw;
            }
            catch (StudioException)
            {
                await ReleaseBookingAsync(booking, key);
                throw;
            }
        }
    }

    private async Task<(bool Settled, bool Found, long? AppointmentId)> TryFindAppointmentAsync(string clientId, string bookingId, DateTime startWall, CancellationToken ct)
    {
        try
        {
            var day = new DateTimeOffset(startWall.Date, TimeSpan.Zero);
            var resp = await _mb.WithStaffToken(t => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = PageSize,
            }, null, ct), ct, "settling the session booking");
            var appt = resp.Appointments?.FirstOrDefault(a => a.PartnerExternalId == bookingId);
            return (true, appt != null, appt?.Id);
        }
        catch (StudioException)
        {
            return (false, false, null);
        }
    }

    // ------------------------------------------------------------------------------------------------- claims

    private sealed record ClaimResult(StudioBooking? Booking, string? ExistingBookingId);

    private async Task<ClaimResult> TryClaimAsync(string key, string owner, string kind, string clientId, CancellationToken ct)
    {
        var booking = new StudioBooking
        {
            Id = Guid.NewGuid().ToString("N"),
            Owner = owner,
            Kind = kind,
            Status = StudioBookingStatus.Pending,
            MindbodyClientId = clientId,
            ClaimKey = key,
            UpdatedUtc = DateTime.UtcNow,
        };
        _db.StudioBookings.Add(booking);
        _db.StudioBookingClaims.Add(new StudioBookingClaim { Key = key, BookingId = booking.Id, CreatedUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
            return new ClaimResult(booking, null);
        }
        catch (DbUpdateException)
        {
            _db.Entry(booking).State = EntityState.Detached;
            foreach (var e in _db.ChangeTracker.Entries<StudioBookingClaim>().Where(e => e.Entity.Key == key).ToList())
                e.State = EntityState.Detached;
            var existing = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing == null) return await TryClaimAsync(key, owner, kind, clientId, ct); // released meanwhile
            return new ClaimResult(null, existing.BookingId);
        }
    }

    /// <summary>Waits for the first request's recorded result. Null means its claim was released (caller proceeds itself).</summary>
    private async Task<StudioBooking?> AwaitBookingAsync(string bookingId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var b = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == bookingId, ct);
            if (b == null) return null;
            if (b.Status is StudioBookingStatus.Booked or StudioBookingStatus.Cancelling) return b;
            if (b.Status == StudioBookingStatus.Cancelled) return null; // cancelled since; the claim is gone, start afresh
            if (DateTime.UtcNow - b.UpdatedUtc > PendingStaleAfter)
                throw new StudioException(503, "An earlier identical request is still being settled with the studio; please try again shortly.");
            await Task.Delay(PollInterval, ct);
        }
    }

    private async Task SaveFinalAsync()
    {
        // The studio has acted: record the result even if the caller has gone away.
        foreach (var b in _db.ChangeTracker.Entries<StudioBooking>()) b.Entity.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseBookingAsync(StudioBooking booking, string key)
    {
        try
        {
            _db.StudioBookings.Remove(booking);
            var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key && c.BookingId == booking.Id);
            if (claim != null) _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release booking claim {Key}", key);
        }
    }

    private static StudioBookingDto ToBookingDto(StudioBooking b, TimeZoneInfo zone) => new()
    {
        BookingId = b.Id,
        Kind = b.Kind,
        Status = b.Status == StudioBookingStatus.Cancelling ? StudioBookingStatus.Booked : b.Status,
        ClassId = b.ClassId,
        StartTime = b.StartTime == null ? null : ToSiteOffset(SiteWall(b.StartTime.Value, zone), zone),
        EndTime = b.EndTime == null ? null : ToSiteOffset(SiteWall(b.EndTime.Value, zone), zone),
        Waitlisted = b.Waitlisted,
    };

    // ------------------------------------------------------------------------------------------------- 4. cancel

    public async Task CancelAsync(string owner, string bookingId, string kind, CancellationToken ct)
    {
        var booking = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == bookingId && b.Owner == owner && b.Kind == kind, ct);
        if (booking == null || booking.Status == StudioBookingStatus.Pending)
            throw new StudioException(404, "There is no such booking.");
        if (booking.Status == StudioBookingStatus.Cancelled) return;

        var cancelKey = "cancel:" + booking.Id;
        _db.StudioBookingClaims.Add(new StudioBookingClaim { Key = cancelKey, BookingId = booking.Id, CreatedUtc = DateTime.UtcNow });
        booking.Status = StudioBookingStatus.Cancelling;
        booking.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);   // claim the cancellation
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            // A repeated DELETE: wait for the first one's result.
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var b = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == bookingId, ct);
                if (b == null || b.Status == StudioBookingStatus.Cancelled) return;
                var claimGone = !await _db.StudioBookingClaims.AnyAsync(c => c.Key == cancelKey, ct);
                if (claimGone) { await CancelAsync(owner, bookingId, kind, ct); return; }
                if (DateTime.UtcNow - b.UpdatedUtc > PendingStaleAfter)
                    throw new StudioException(503, "The cancellation is still being settled with the studio; please try again shortly.");
                await Task.Delay(PollInterval, ct);
            }
        }

        try
        {
            if (kind == StudioBookingKind.Class)
            {
                await _mb.WithStaffToken(t => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = booking.MindbodyClientId,
                        SendEmail = false,
                    },
                }, MindbodyGatewayOptions.NoRetry, ct), ct, "cancelling the class booking");
            }
            else
            {
                await _mb.WithStaffToken(t => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest
                    {
                        AppointmentId = booking.AppointmentId!.Value,
                        Execute = "cancel",
                        SendEmail = false,
                    },
                }, MindbodyGatewayOptions.NoRetry, ct), ct, "cancelling the session booking");
            }
            booking.Status = StudioBookingStatus.Cancelled;
            booking.UpdatedUtc = DateTime.UtcNow;
            // The booking's own claim is cleared so the shopper can book the same thing again later.
            var own = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == booking.ClaimKey && c.BookingId == booking.Id);
            if (own != null) _db.StudioBookingClaims.Remove(own);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var settled = await SettleCancelAsync(booking, ct);
            if (settled == true)
            {
                booking.Status = StudioBookingStatus.Cancelled;
                booking.UpdatedUtc = DateTime.UtcNow;
                var own = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == booking.ClaimKey && c.BookingId == booking.Id);
                if (own != null) _db.StudioBookingClaims.Remove(own);
                await _db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            if (settled == false) await RevertCancelAsync(booking, cancelKey);
            else _logger.LogWarning(ex, "Cancellation of {Id} has an unknown outcome; left in Cancelling", booking.Id);
            throw new StudioException(503, "The studio did not confirm the cancellation; please try again.", ex);
        }
        catch (StudioException)
        {
            await RevertCancelAsync(booking, cancelKey);
            throw;
        }
    }

    private async Task RevertCancelAsync(StudioBooking booking, string cancelKey)
    {
        try
        {
            booking.Status = StudioBookingStatus.Booked;
            booking.UpdatedUtc = DateTime.UtcNow;
            var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == cancelKey);
            if (claim != null) _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release cancellation claim {Key}", cancelKey);
        }
    }

    /// <summary>True: gone at the studio; false: still booked; null: could not tell.</summary>
    private async Task<bool?> SettleCancelAsync(StudioBooking booking, CancellationToken ct)
    {
        try
        {
            if (booking.Kind == StudioBookingKind.Class)
            {
                var day = new DateTimeOffset(booking.StartTime!.Value.DateTime.Date, TimeSpan.Zero);
                var resp = await _mb.WithStaffToken(t => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = t, RequestClientId = booking.MindbodyClientId,
                    RequestStartDate = day, RequestEndDate = day.AddDays(1), RequestLimit = PageSize,
                }, null, ct), ct, "settling the cancellation");
                return !(resp.Visits?.Any(v => v.ClassId == booking.ClassId && v.LateCancelled != true) ?? false);
            }
            else
            {
                var day = new DateTimeOffset(booking.StartTime!.Value.DateTime.Date, TimeSpan.Zero);
                var resp = await _mb.WithStaffToken(t => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = t, RequestClientId = booking.MindbodyClientId,
                    RequestStartDate = day, RequestEndDate = day, RequestLimit = PageSize,
                }, null, ct), ct, "settling the cancellation");
                var appt = resp.Appointments?.FirstOrDefault(a => a.Id == booking.AppointmentId);
                return appt == null || appt.Status?.Value is "Cancelled" or "LateCancelled";
            }
        }
        catch (StudioException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------- 5. trainers

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var all = new List<Staff>();
        var truncated = true;
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var off = offset;
            var resp = await _mb.WithStaffToken(t => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, null, ct), ct, "listing trainers");
            var got = resp.StaffMembers ?? new List<Staff>();
            all.AddRange(got);
            offset += PageSize;
            var total = resp.PaginationResponse?.TotalResults;
            if (got.Count == 0 || total == null || offset >= total) { truncated = false; break; }
        }
        var trainers = all
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new StudioTrainerDto
            {
                Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, Name = s.Name, DisplayName = s.DisplayName,
                Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Bio = s.Bio, ImageUrl = s.ImageUrl, Active = s.Active, ClassTeacher = s.ClassTeacher,
                AppointmentInstructor = s.AppointmentInstructor, EmpId = s.EmpId,
            }).ToList();
        return new StudioTrainerListDto { Trainers = trainers, Truncated = truncated };
    }
}

internal static class MindbodyGatewayOptions
{
    public static MindbodyPublicApi.Core.RequestOptions NoRetry => MindbodyGateway.NoRetry;
}
