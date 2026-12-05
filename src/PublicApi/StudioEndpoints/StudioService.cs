using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using ReqAppointment = MindbodyPublicApi.Requests.AppointmentApi;
using ReqClass = MindbodyPublicApi.Requests.ClassApi;
using ReqClient = MindbodyPublicApi.Requests.ClientApi;
using ReqSite = MindbodyPublicApi.Requests.SiteApi;
using ReqStaff = MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio bookings on top of Mindbody. Every write follows: claim (a row of our own, refused by its primary key for a
/// second caller) -> Mindbody call -> record the result. Failures are answered as <see cref="StudioException"/>.
/// </summary>
public class StudioService
{
    /// <summary>Days ahead a shopper can list or book classes; one constant so listing and booking agree.</summary>
    public const int HorizonDays = 60;
    /// <summary>Days ahead an administrator can place a shopper in a class of the timetable.</summary>
    public const int AdminHorizonDays = 366;
    public const int MaxSlotDays = 31;
    private const int PageSize = 100;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly StudioGateway _gw;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _log;

    public StudioService(StudioGateway gw, SiteClock clock, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> log)
    {
        _gw = gw;
        _clock = clock;
        _db = db;
        _users = users;
        _log = log;
    }

    private string Site => _gw.SiteId;

    private static DateTimeOffset DateParam(DateTime localDate) =>
        new(DateTime.SpecifyKind(localDate.Date, DateTimeKind.Unspecified), TimeSpan.Zero);

    private static string? TrainerName(Staff? s) =>
        s is null ? null : !string.IsNullOrWhiteSpace(s.DisplayName) ? s.DisplayName
        : !string.IsNullOrWhiteSpace(s.FirstName) ? s.FirstName : s.Name;

    /// <summary>The studio always sends a WaitlistInfo object; a visit is on the waitlist only when it carries a waitlist id.</summary>
    private static bool IsWaitlisted(VisitWithWaitlistInfo? visit) => visit?.WaitlistInfo?.WaitlistId is not null;

    private static bool IsCancelled(Status? status) =>
        status == Status.Cancelled || status == Status.LateCancelled;

    private static bool IsCancelled(AppointmentStatus? status) =>
        status == AppointmentStatus.Cancelled || status == AppointmentStatus.LateCancelled;

    // ------------------------------------------------------------------ Feature 1: classes

    public async Task<StudioClassListResponse> ListClassesAsync(string? userName, DateTime? from, DateTime? to, string correlation, CancellationToken ct)
    {
        try
        {
            var zone = await _clock.ZoneAsync(ct);
            var today = SiteClock.TodayAtSite(zone);
            var start = (from ?? today).Date;
            var end = (to ?? (from is null ? today.AddDays(7) : start.AddDays(7))).Date;
            if (to is null && from is not null) end = start.AddDays(7);
            if (end < start) throw new StudioException(400, "'from' must not be after 'to'.");
            if ((end - start).TotalDays > HorizonDays) throw new StudioException(400, $"The range may span at most {HorizonDays} days.");
            if (end < today) throw new StudioException(400, "The range lies in the past.");

            // No viewing client id is sent: with one, IsAvailable turns into "may THIS client book without paying", which hides
            // classes the studio does let the shopper take (unpaid reservations). The listing and booking share this one view.
            string? viewer = null;

            var now = DateTimeOffset.UtcNow;
            var result = new List<StudioClassDto>();
            var (classes, complete, total) = await WalkClassesAsync(start, end, null, viewer, hideCancelled: true, schedulingWindow: true, zone, ct);
            foreach (var (c, s, e) in classes)
            {
                if (!ShopperAttendable(c, s, now)) continue;
                if (s.Date < start || s.Date > end) continue;
                result.Add(ToDto(c, s, e));
            }
            return new StudioClassListResponse(start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"), complete, total,
                result.OrderBy(r => r.StartTime, StringComparer.Ordinal).ToList());
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw _gw.Translate(ex, correlation);
        }
    }

    /// <summary>The single predicate for "a shopper can attend this class" (used by the listing and by booking).</summary>
    private static bool ShopperAttendable(Class c, DateTimeOffset localStart, DateTimeOffset now) =>
        c.Active != false && c.IsCanceled != true && c.IsAvailable != false && !IsFull(c) && localStart > now;

    /// <summary>An administrator may place a shopper in any class of the timetable that is not cancelled, not full and not over.</summary>
    private static bool AdminPlaceable(Class c, DateTimeOffset localStart, DateTimeOffset now) =>
        c.IsCanceled != true && !IsFull(c) && localStart > now;

    private static bool IsFull(Class c) => c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max;

    private StudioClassDto ToDto(Class c, DateTimeOffset s, DateTimeOffset e) => new(
        c.Id ?? 0, c.ClassDescription?.Name, c.ClassDescription?.Description, SiteClock.Iso(s), SiteClock.Iso(e),
        c.Location is null ? null : new StudioLocationDto(c.Location.Id, c.Location.Name),
        c.Staff is null ? null : new ShopperTrainerDto(c.Staff.Id, TrainerName(c.Staff), c.Staff.ImageUrl),
        c.MaxCapacity is int m && c.TotalBooked is int b ? Math.Max(0, m - b) : null);

    private async Task<(List<(Class Class, DateTimeOffset Start, DateTimeOffset End)> Items, bool Complete, int Total)> WalkClassesAsync(
        DateTime start, DateTime end, int? classId, string? viewer, bool hideCancelled, bool schedulingWindow, TimeZoneInfo zone, CancellationToken ct)
    {
        const int maxPages = 20;
        var items = new List<(Class, DateTimeOffset, DateTimeOffset)>();
        var offset = 0;
        var total = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var capture = new OffsetCapture();
            var response = await _gw.StaffAsync((auth, token) => _gw.Client.ClassApi.GetClasses(new ReqClass.GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                RequestClassIds = classId is int id ? [id] : null,
                RequestClientId = viewer,
                RequestStartDateTime = DateParam(start),
                RequestEndDateTime = DateParam(end.AddDays(1)),   // the studio's end bound is exclusive of the end day
                RequestHideCanceledClasses = hideCancelled,
                RequestSchedulingWindow = schedulingWindow,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, capture.Options, token), ct);

            var batch = response.Classes ?? [];
            foreach (var c in batch)
            {
                if (c.StartDateTime is not DateTimeOffset cs || c.EndDateTime is not DateTimeOffset ce) continue;
                items.Add((c, SiteClock.FromProvider(cs, capture.Label, zone), SiteClock.FromProvider(ce, capture.Label, zone)));
            }
            total = response.PaginationResponse?.TotalResults ?? items.Count;
            offset += PageSize;
            if (batch.Count == 0 || offset >= total) return (items, true, total);
        }
        return (items, false, total);   // the page cap stopped the walk: the caller is told (isComplete = false)
    }

    // ------------------------------------------------------------------ Feature 2: session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateTime? from, DateTime? to, string correlation, CancellationToken ct)
    {
        try
        {
            var zone = await _clock.ZoneAsync(ct);
            if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");
            var start = from.Value.Date;
            var end = to.Value.Date;
            if (end < start) throw new StudioException(400, "'from' must not be after 'to'.");
            if ((end - start).TotalDays >= MaxSlotDays) throw new StudioException(400, $"The range may span at most {MaxSlotDays} days.");

            var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
            var minutes = type.DefaultTimeLength is int m and > 0 ? m : 60;

            var times = await _gw.StaffAsync((auth, token) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new ReqAppointment.GetActiveSessionTimesOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: token), ct);

            var grid = times.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
            var parsed = new List<TimeSpan>();
            foreach (var raw in grid)
            {
                if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var tod))
                {
                    _log.LogError("Unparseable session time '{Raw}' from the studio. Correlation={Correlation}", raw, correlation);
                    throw new StudioException(503, "The studio returned session times in an unexpected format.");
                }
                parsed.Add(tod);
            }

            var now = DateTimeOffset.UtcNow;
            var slots = new List<StudioSlotDto>();
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                foreach (var tod in parsed.Distinct().OrderBy(t => t))
                {
                    var s = SiteClock.FromWall(day + tod, zone);
                    if (s <= now) continue;
                    slots.Add(new StudioSlotDto(SiteClock.Iso(s), SiteClock.Iso(s.AddMinutes(minutes))));
                }
            }
            return new StudioSlotListResponse(sessionTypeId, type.Name, true, slots);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw _gw.Translate(ex, correlation);
        }
    }

    /// <summary>The session type must be one the studio offers online and must be an appointment type.</summary>
    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        for (var page = 0; page < 10; page++)
        {
            var offset = page * PageSize;
            var response = await _gw.StaffAsync((auth, token) => _gw.Client.SiteApi.GetSessionTypes(new ReqSite.GetSessionTypesOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: token), ct);

            var batch = response.SessionTypes ?? [];
            var hit = batch.FirstOrDefault(t => t.Id == sessionTypeId);
            if (hit is not null)
            {
                if (hit.Type != Type1.Appointment)
                    throw new StudioException(400, "That session type is not a one-to-one session type.");
                return hit;
            }
            var total = response.PaginationResponse?.TotalResults ?? 0;
            if (batch.Count == 0 || offset + PageSize >= total)
                throw new StudioException(404, "Unknown session type.");
        }
        throw new StudioException(503, "The list of session types could not be fully read.");
    }

    // ------------------------------------------------------------------ studio clients

    private async Task<(string Email, string FirstName, string LastName)> IdentityAsync(string userName, FirstBookingDetails? d)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? user?.UserName ?? userName;
        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(d?.FirstName) ? (local.Length > 0 ? local : "Shopper") : d!.FirstName!.Trim();
        var last = string.IsNullOrWhiteSpace(d?.LastName) ? "eShop" : d!.LastName!.Trim();
        return (email, first, last);
    }

    /// <summary>Returns the shopper's studio client, creating it once from the eShop identity when it does not exist yet.</summary>
    private async Task<StudioClient> EnsureClientAsync(string userName, FirstBookingDetails? details, string correlation, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is { Status: StudioClient.Linked }) return row;

            if (row is null)
            {
                await ValidateDetailsAsync(details, ct);
                var (email, first, last) = await IdentityAsync(userName, details);
                var claim = new StudioClient
                {
                    UserName = userName, Status = StudioClient.Creating, NewId = NewClientReference(),
                    Email = email, FirstName = first, LastName = last, HomeLocationId = details!.HomeLocationId!.Value,
                };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);          // the claim: a second caller is refused by the primary key
                }
                catch (DbUpdateException)
                {
                    _db.Entry(claim).State = EntityState.Detached;
                    continue;                                // somebody else claimed it: reload and handle their row
                }
                row = claim;
                return await CreateClientAsync(row, details, correlation, ct);
            }

            // Creating / Unknown: an earlier attempt may or may not have reached Mindbody. Settle it by re-reading.
            var found = await FindClientAsync(row, ct);
            if (found is not null) return await LinkAsync(row, found, ct);
            if (row.Status == StudioClient.Creating && DateTime.UtcNow - row.CreatedUtc < StaleClaim)
                throw new StudioException(409, "Your studio profile is being created; please retry in a moment.");

            // absent after a complete re-read (or a stale claim): create it now
            await ValidateDetailsAsync(details, ct);
            row.HomeLocationId = details!.HomeLocationId!.Value;
            return await CreateClientAsync(row, details, correlation, ct);
        }
        throw new StudioException(409, "Your studio profile is being created; please retry in a moment.");
    }

    private static string NewClientReference() =>
        RandomNumberGenerator.GetInt32(200_000_000, int.MaxValue).ToString(CultureInfo.InvariantCulture);   // outside 100000000-101000000

    private async Task<StudioClient> LinkAsync(StudioClient row, string clientId, CancellationToken ct)
    {
        row.MindbodyClientId = clientId;
        row.Status = StudioClient.Linked;
        await _db.SaveChangesAsync(ct);
        return row;
    }

    private async Task<StudioClient> CreateClientAsync(StudioClient row, FirstBookingDetails details, string correlation, CancellationToken ct)
    {
        var dob = new DateTimeOffset(DateTime.SpecifyKind(details.DateOfBirth!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero);
        AddClientRequest Body(bool reactivate) => new()
        {
            FirstName = row.FirstName,
            LastName = row.LastName,
            Email = row.Email,
            NewId = row.NewId,
            AddressLine1 = details.AddressLine1!.Trim(),
            City = details.City!.Trim(),
            State = details.State!.Trim(),
            PostalCode = details.PostalCode!.Trim(),
            BirthDate = dob,
            MobilePhone = details.MobilePhone!.Trim(),
            ReferredBy = details.ReferredBy,
            HomeLocation = new Location { Id = details.HomeLocationId },
            ReactivateInactiveClient = reactivate ? true : null,
        };

        try
        {
            var created = await AddClientAsync(Body(false), ct);
            return await LinkAsync(row, created, ct);
        }
        catch (Exception ex) when (StudioGateway.IsClientRefusal(ex))
        {
            // R1: the client already exists (our own earlier timed-out create, or a returning client). Adopt it.
            var existing = await FindDuplicateAsync(row, ct);
            if (existing is { } dup)
            {
                _log.LogWarning("Studio client already existed; adopting it for {User} (active={Active}) Correlation={Correlation}", row.UserName, dup.Active, correlation);
                if (dup.Active) return await LinkAsync(row, dup.Id, ct);
                var reactivated = await AddClientAsync(Body(true), ct);        // the one resend, with the inactive client reactivated
                return await LinkAsync(row, reactivated, ct);
            }
            await ReleaseClientClaimAsync(row, ct);
            throw _gw.Translate(ex, correlation);
        }
        catch (Exception ex) when (StudioGateway.IsUnknownOutcome(ex))
        {
            // Unknown outcome: settle by re-reading with our NewId / the names + email.
            try
            {
                var found = await FindClientAsync(row, ct);
                if (found is not null)
                {
                    _log.LogWarning("Studio client create settled by re-read for {User} Correlation={Correlation}", row.UserName, correlation);
                    return await LinkAsync(row, found, ct);
                }
            }
            catch (Exception reread) when (reread is not StudioException)
            {
                _log.LogWarning(reread, "Re-read after unknown client create failed too Correlation={Correlation}", correlation);
            }
            row.Status = StudioClient.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw _gw.Translate(ex, correlation);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            await ReleaseClientClaimAsync(row, ct);
            throw _gw.Translate(ex, correlation);
        }
    }

    private async Task ReleaseClientClaimAsync(StudioClient row, CancellationToken ct)
    {
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<string> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        var response = await _gw.StaffAsync((auth, token) => _gw.Client.ClientApi.AddClient(new ReqClient.AddClientOperationRequest
        {
            SiteId = Site,
            Authorization = auth,
            Body = body,
        }, cancellationToken: token), ct);
        return response.Client?.Id ?? throw new StudioException(503, "The studio did not return the new client.");
    }

    /// <summary>Re-read by our NewId (the client's id), then by first name + last name + email.</summary>
    private async Task<string?> FindClientAsync(StudioClient row, CancellationToken ct)
    {
        var byId = await _gw.StaffAsync((auth, token) => _gw.Client.ClientApi.GetClients(new ReqClient.GetClientsOperationRequest
        {
            SiteId = Site,
            Authorization = auth,
            RequestClientIDs = [row.NewId],
            RequestIncludeInactive = true,
        }, cancellationToken: token), ct);
        var hit = byId.Clients?.FirstOrDefault(c => c.Id == row.NewId);
        if (hit is not null) return hit.Id;
        var dup = await FindDuplicateAsync(row, ct);
        return dup?.Id;
    }

    private async Task<(string Id, bool Active)?> FindDuplicateAsync(StudioClient row, CancellationToken ct)
    {
        var dups = await _gw.StaffAsync((auth, token) => _gw.Client.ClientApi.GetClientDuplicates(new ReqClient.GetClientDuplicatesOperationRequest
        {
            SiteId = Site,
            Authorization = auth,
            RequestEmail = row.Email,
            RequestFirstName = row.FirstName,
            RequestLastName = row.LastName,
        }, cancellationToken: token), ct);
        var id = dups.ClientDuplicates?.FirstOrDefault(d => d.Id is not null)?.Id;
        if (id is null) return null;
        var clients = await _gw.StaffAsync((auth, token) => _gw.Client.ClientApi.GetClients(new ReqClient.GetClientsOperationRequest
        {
            SiteId = Site,
            Authorization = auth,
            RequestClientIDs = [id],
            RequestIncludeInactive = true,
        }, cancellationToken: token), ct);
        var client = clients.Clients?.FirstOrDefault(c => c.Id == id);
        return (id, client?.Active != false);
    }

    private async Task ValidateDetailsAsync(FirstBookingDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d is null) missing.AddRange(["homeLocationId", "addressLine1", "city", "state", "postalCode", "dateOfBirth", "mobilePhone", "referredBy"]);
        else
        {
            if (d.HomeLocationId is null) missing.Add("homeLocationId");
            if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
            if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
            if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
            if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
            if (d.DateOfBirth is null) missing.Add("dateOfBirth");
            if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
            if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        }
        if (missing.Count > 0)
            throw new StudioException(422, "First booking needs these details in 'details': " + string.Join(", ", missing) + ".");
        if (d!.DateOfBirth!.Value.Date >= DateTime.UtcNow.Date)
            throw new StudioException(400, "dateOfBirth must be in the past.");

        // the site's own required fields that this app does not collect
        var required = await _gw.StaffAsync((auth, token) => _gw.Client.ClientApi.GetRequiredClientFields(new ReqClient.GetRequiredClientFieldsRequest
        {
            SiteId = Site,
            Authorization = auth,
        }, cancellationToken: token), ct);
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var uncovered = (required.RequiredClientFields ?? []).Where(f => !covered.Contains(f)).ToList();
        if (uncovered.Count > 0)
            throw new StudioException(400, "The studio also requires: " + string.Join(", ", uncovered) + ", which the app cannot collect.");

        // home location must be one the studio offers
        var location = false;
        for (var page = 0; page < 10 && !location; page++)
        {
            var offset = page * PageSize;
            var locations = await _gw.StaffAsync((auth, token) => _gw.Client.SiteApi.GetLocations(new ReqSite.GetLocationsOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: token), ct);
            var batch = locations.Locations ?? [];
            location = batch.Any(l => l.Id == d.HomeLocationId);
            var total = locations.PaginationResponse?.TotalResults ?? 0;
            if (batch.Count == 0 || offset + PageSize >= total) break;
        }
        if (!location) throw new StudioException(400, "homeLocationId is not one of the studio's locations.");

        // how they heard of the studio: one of the studio's own referral types
        var referrals = await _gw.StaffAsync((auth, token) => _gw.Client.ClientApi.GetClientReferralTypes(new ReqClient.GetClientReferralTypesOperationRequest
        {
            SiteId = Site,
            Authorization = auth,
        }, cancellationToken: token), ct);
        var canonical = (referrals.ReferralTypes ?? []).FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        d.ReferredBy = canonical;
    }

    // ------------------------------------------------------------------ claims

    private sealed record Claim(StudioBooking Row, bool Owned);

    /// <summary>Inserts the claim row; a second caller is refused by the (ClaimKey, Generation) primary key and gets the earlier row.</summary>
    private async Task<Claim> ClaimAsync(string claimKey, Func<int, StudioBooking> make, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var latest = await _db.StudioBookings.Where(b => b.ClaimKey == claimKey).OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (latest is not null && latest.Status != StudioBooking.Cancelled)
                return new Claim(latest, false);

            var row = make((latest?.Generation ?? 0) + 1);
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(row, true);
            }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;   // lost the race: reload the winner's row
            }
        }
        throw new StudioException(409, "This booking is being processed; please retry in a moment.");
    }

    /// <summary>The live claim for this key, if any (a cancelled one does not count: the shopper may book again).</summary>
    private async Task<StudioBooking?> PeekClaimAsync(string claimKey, CancellationToken ct)
    {
        var latest = await _db.StudioBookings.Where(b => b.ClaimKey == claimKey).OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
        return latest is not null && latest.Status != StudioBooking.Cancelled ? latest : null;
    }

    private async Task SetStatusAsync(StudioBooking row, string status, long? providerId, CancellationToken ct)
    {
        row.Status = status;
        if (providerId is not null) row.ProviderBookingId = providerId;
        row.Version = Guid.NewGuid().ToString("N");
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        if (_db.Entry(row).State == EntityState.Detached) return;   // already released
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static StudioBookingResponse ToResponse(StudioBooking b, TimeZoneInfo zone, bool existed) => new(
        b.ProviderBookingId ?? 0, b.Kind, b.TargetId,
        SiteClock.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.StartUtc, DateTimeKind.Utc)), zone)),
        SiteClock.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.EndUtc, DateTimeKind.Utc)), zone)),
        b.Status, existed);

    // ------------------------------------------------------------------ Feature 3a / 6: class bookings

    public Task<StudioBookingResponse> BookClassAsync(string userName, ClassBookingRequest request, string correlation, CancellationToken ct) =>
        BookClassCoreAsync(userName, request.ClassId, request.Details, admin: false, correlation, ct);

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminClassBookingRequest request, string correlation, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' is required.");
        var user = await _users.FindByNameAsync(request.Shopper);
        if (user?.UserName is null) throw new StudioException(404, "No such shopper.");
        return await BookClassCoreAsync(user.UserName, request.ClassId, request.Details, admin: true, correlation, ct);
    }

    private async Task<StudioBookingResponse> BookClassCoreAsync(string userName, int classId, FirstBookingDetails? details, bool admin, string correlation, CancellationToken ct)
    {
        try
        {
            if (classId <= 0) throw new StudioException(400, "'classId' is required.");
            var zone = await _clock.ZoneAsync(ct);
            var key = $"class:{userName.ToLowerInvariant()}:{classId}";

            // a repeat of a request already claimed (the app re-sends on a timeout) is answered from that claim
            var prior = await PeekClaimAsync(key, ct);
            if (prior is not null) return await ExistingAsync(prior, zone, correlation, ct, retry: () => BookClassCoreAsync(userName, classId, details, admin, correlation, ct));

            var client = await EnsureClientAsync(userName, details, correlation, ct);

            // the class must be one this caller may book: the same lookup/predicate the listing uses
            var today = SiteClock.TodayAtSite(zone);
            var (found, _, _) = await WalkClassesAsync(today, today.AddDays(admin ? AdminHorizonDays : HorizonDays), classId, null,
                hideCancelled: true, schedulingWindow: !admin, zone, ct);
            var match = found.FirstOrDefault(f => f.Class.Id == classId);
            var now = DateTimeOffset.UtcNow;
            if (match.Class is null) throw new StudioException(404, "No such class is open for booking.");
            if (!(admin ? AdminPlaceable(match.Class, match.Start, now) : ShopperAttendable(match.Class, match.Start, now)))
            {
                // A class this client is already in stops being "available" to them: that is the same request done earlier
                // (a lost claim, an earlier attempt), not a refusal. Answer with the booking the studio holds.
                var held = await AdoptExistingClassBookingAsync(userName, client, classId, match, key, zone, ct);
                if (held is not null) return held;
                throw new StudioException(409, IsFull(match.Class) ? "The class is full." : "That class cannot be booked.");
            }

            var claim = await ClaimAsync(key, gen => new StudioBooking
            {
                ClaimKey = key, Generation = gen, UserName = userName, Kind = StudioBooking.KindClass, MindbodyClientId = client.MindbodyClientId!,
                TargetId = classId, StartUtc = match.Start.UtcDateTime, EndUtc = match.End.UtcDateTime, LocalDate = match.Start.ToString("yyyy-MM-dd"),
                LocationId = match.Class.Location?.Id,
            }, ct);
            if (!claim.Owned) return await ExistingAsync(claim.Row, zone, correlation, ct, retry: () => BookClassCoreAsync(userName, classId, details, admin, correlation, ct));

            return await SendClassBookingAsync(claim.Row, zone, correlation, ct);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw _gw.Translate(ex, correlation);
        }
    }

    private async Task<StudioBookingResponse?> AdoptExistingClassBookingAsync(
        string userName, StudioClient client, int classId, (Class Class, DateTimeOffset Start, DateTimeOffset End) match, string key, TimeZoneInfo zone, CancellationToken ct)
    {
        var probe = new StudioBooking
        {
            ClaimKey = key, Generation = 1, UserName = userName, Kind = StudioBooking.KindClass, MindbodyClientId = client.MindbodyClientId!,
            TargetId = classId, StartUtc = match.Start.UtcDateTime, EndUtc = match.End.UtcDateTime, LocalDate = match.Start.ToString("yyyy-MM-dd"),
            LocationId = match.Class.Location?.Id,
        };
        var visit = await FindClassVisitAsync(probe, ct);
        if (visit?.Id is not long id || IsCancelled(visit.AppointmentStatus) || IsWaitlisted(visit)) return null;

        var latest = await _db.StudioBookings.Where(b => b.ClaimKey == key).OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
        probe.Generation = (latest?.Generation ?? 0) + 1;
        probe.ProviderBookingId = id;
        probe.Status = StudioBooking.Booked;
        _db.StudioBookings.Add(probe);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(probe).State = EntityState.Detached;
            var again = await PeekClaimAsync(key, ct);
            if (again is { Status: StudioBooking.Booked }) return ToResponse(again, zone, true);
            throw new StudioException(409, "This booking is being processed; please retry in a moment.");
        }
        _log.LogInformation("Class already booked at the studio: user={User} class={Class} booking={Booking} result=already-existed", userName, classId, id);
        return ToResponse(probe, zone, true);
    }

    private async Task<StudioBookingResponse> SendClassBookingAsync(StudioBooking row, TimeZoneInfo zone, string correlation, CancellationToken ct)
    {
        try
        {
            // The studio does not refuse a second booking of the same class for the same client, so look before writing:
            // a visit already there (a lost claim, an earlier attempt, an admin placement) is the answer.
            var already = await FindClassVisitAsync(row, ct);
            if (already?.Id is long existingId && !IsCancelled(already.AppointmentStatus) && !IsWaitlisted(already))
            {
                _log.LogWarning("Class already booked at the studio; answering with visit {Booking} Correlation={Correlation}", existingId, correlation);
                await SetStatusAsync(row, StudioBooking.Booked, existingId, CancellationToken.None);
                return ToResponse(row, zone, true);
            }

            var response = await _gw.StaffAsync((auth, token) => _gw.Client.ClassApi.AddClientToClass(new ReqClass.AddClientToClassOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                Body = new AddClientToClassRequest { ClientId = row.MindbodyClientId, ClassId = row.TargetId, BookAsDropIn = true, Waitlist = false, SendEmail = false },
            }, cancellationToken: token), ct);

            var visit = response.Visit;
            if (visit?.WaitlistEntryId is not null)
            {
                await ReleaseAsync(row);
                throw new StudioException(409, "The class is full; you were not booked.");
            }
            if (visit?.Id is long id)
            {
                await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                _log.LogInformation("Class booked: user={User} class={Class} booking={Booking} result=created", row.UserName, row.TargetId, id);
                return ToResponse(row, zone, false);
            }
            return await SettleClassAsync(row, zone, correlation, ct, new StudioException(503, "The studio did not confirm the booking."));
        }
        catch (StudioException) when (row.Status == StudioBooking.Pending)
        {
            await ReleaseAsync(row);       // refused before anything was sent (or the studio refused it): the claim is released
            throw;
        }
        catch (Exception ex) when (ex is not StudioException && StudioGateway.IsClientRefusal(ex))
        {
            // R2: the client is already in this class (work already done): answer with what the re-read finds.
            var visit = await FindClassVisitAsync(row, ct);
            if (visit?.Id is long id && !IsCancelled(visit.AppointmentStatus) && !IsWaitlisted(visit))
            {
                _log.LogWarning("Class already booked at the studio; answering with the existing visit {Booking} Correlation={Correlation}", id, correlation);
                await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                return ToResponse(row, zone, true);
            }
            await ReleaseAsync(row);
            throw _gw.Translate(ex, correlation);
        }
        catch (Exception ex) when (ex is not StudioException && StudioGateway.IsUnknownOutcome(ex))
        {
            return await SettleClassAsync(row, zone, correlation, ct, _gw.Translate(ex, correlation));
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            await ReleaseAsync(row);
            throw _gw.Translate(ex, correlation);
        }
    }

    /// <summary>Unknown outcome of AddClientToClass: re-read the client's schedule instead of reporting a failure.</summary>
    private async Task<StudioBookingResponse> SettleClassAsync(StudioBooking row, TimeZoneInfo zone, string correlation, CancellationToken ct, StudioException original)
    {
        try
        {
            var visit = await FindClassVisitAsync(row, CancellationToken.None);
            if (visit?.Id is long id && !IsCancelled(visit.AppointmentStatus) && !IsWaitlisted(visit))
            {
                _log.LogWarning("Class booking settled by re-read: booking {Booking} Correlation={Correlation}", id, correlation);
                await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                return ToResponse(row, zone, false);
            }
            await ReleaseAsync(row);       // complete re-read, nothing there: the write did not land
            throw new StudioException(503, "The booking could not be completed; please try again.", original);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            _log.LogError(ex, "Class booking outcome unknown, left for the next attempt to settle. Correlation={Correlation}", correlation);
            await SetStatusAsync(row, StudioBooking.Unknown, null, CancellationToken.None);
            throw new StudioException(503, "The booking outcome is being confirmed; please retry.", ex);
        }
    }

    /// <param name="exact">true: look for the one visit whose id was recorded (cancel); false: any live visit of this client in the class (book).</param>
    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(StudioBooking row, CancellationToken ct, bool exact = false)
    {
        var date = DateTime.ParseExact(row.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var capture = new OffsetCapture();
        var response = await _gw.StaffAsync((auth, token) => _gw.Client.ClientApi.GetClientSchedule(new ReqClient.GetClientScheduleOperationRequest
        {
            SiteId = Site,
            Authorization = auth,
            RequestClientId = row.MindbodyClientId,
            RequestStartDate = DateParam(date),
            RequestEndDate = DateParam(date.AddDays(1)),   // the studio's end bound excludes the end day
            RequestLimit = PageSize,
            RequestOffset = 0,
        }, capture.Options, token), ct);
        if ((response.Visits?.Count ?? 0) >= PageSize && (response.PaginationResponse?.TotalResults ?? 0) > PageSize)
            throw new StudioException(503, "The client's schedule could not be fully read.");   // cut short = inconclusive, never "absent"
        return response.Visits?
            .Where(v => v.ClassId == row.TargetId && (exact ? v.Id == row.ProviderBookingId : !IsCancelled(v.AppointmentStatus)))
            .OrderBy(v => IsCancelled(v.AppointmentStatus) ? 1 : 0)
            .FirstOrDefault();
    }

    /// <summary>A claim another request (or an earlier attempt of the same shopper) already holds.</summary>
    private async Task<StudioBookingResponse> ExistingAsync(StudioBooking row, TimeZoneInfo zone, string correlation, CancellationToken ct, Func<Task<StudioBookingResponse>> retry)
    {
        if (row.Status == StudioBooking.Booked) return ToResponse(row, zone, true);
        if (row.Status == StudioBooking.Cancelling) throw new StudioException(409, "This booking is being cancelled; please retry in a moment.");

        // Pending / Unknown: settle by re-reading; only a stale claim with nothing at the studio is released and retried.
        try
        {
            if (row.Kind == StudioBooking.KindClass)
            {
                var visit = await FindClassVisitAsync(row, ct);
                if (visit?.Id is long id && !IsCancelled(visit.AppointmentStatus) && !IsWaitlisted(visit))
                {
                    await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                    return ToResponse(row, zone, true);
                }
            }
            else
            {
                var appt = await FindAppointmentAsync(row, ct);
                if (appt?.Id is long id && !IsCancelled(appt.Status))
                {
                    await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                    return ToResponse(row, zone, true);
                }
            }
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw _gw.Translate(ex, correlation);
        }
        if (DateTime.UtcNow - row.CreatedUtc < StaleClaim && row.Status == StudioBooking.Pending)
            throw new StudioException(409, "This booking is being processed; please retry in a moment.");
        await ReleaseAsync(row);
        return await retry();
    }

    // ------------------------------------------------------------------ Feature 3b: appointment bookings

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, AppointmentBookingRequest request, string correlation, CancellationToken ct)
    {
        try
        {
            var zone = await _clock.ZoneAsync(ct);
            if (request.SessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
            if (!TryParseWithOffset(request.StartTime, out var requested))
                throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with its UTC offset.");

            var type = await RequireAppointmentTypeAsync(request.SessionTypeId, ct);
            var minutes = type.DefaultTimeLength is int m and > 0 ? m : 60;
            var local = TimeZoneInfo.ConvertTime(requested, zone);
            var start = SiteClock.FromWall(local.DateTime, zone);
            if (start <= DateTimeOffset.UtcNow) throw new StudioException(400, "'startTime' must be in the future.");
            var end = start.AddMinutes(minutes);

            var key = $"appt:{userName.ToLowerInvariant()}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";
            var prior = await PeekClaimAsync(key, ct);
            if (prior is not null) return await ExistingAsync(prior, zone, correlation, ct, retry: () => BookAppointmentAsync(userName, request, correlation, ct));

            // the start must be one of the studio's start increments for this session type ...
            var grid = await _gw.StaffAsync((auth, token) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new ReqAppointment.GetActiveSessionTimesOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                RequestSessionTypeIds = [request.SessionTypeId],
            }, cancellationToken: token), ct);
            var offered = grid.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == request.SessionTypeId)?.ActiveSessionTimes ?? [];
            // (a type with no published start increments is bookable on its trainers' availability alone)
            if (offered.Count > 0 && !offered.Any(t => TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var tod) && tod == local.TimeOfDay))
                throw new StudioException(409, "The studio does not start sessions of this type at that time.");

            // ... and a trainer must actually be free then
            var (availability, resourceId) = await FindFreeTrainerAsync(request, type, start, end, zone, ct);

            var client = await EnsureClientAsync(userName, request.Details, correlation, ct);
            var claim = await ClaimAsync(key, gen => new StudioBooking
            {
                ClaimKey = key, Generation = gen, UserName = userName, Kind = StudioBooking.KindAppointment, MindbodyClientId = client.MindbodyClientId!,
                TargetId = request.SessionTypeId, StartUtc = start.UtcDateTime, EndUtc = end.UtcDateTime, LocalDate = start.ToString("yyyy-MM-dd"),
                StaffId = availability.Staff!.Id, LocationId = availability.Location!.Id,
            }, ct);
            if (!claim.Owned) return await ExistingAsync(claim.Row, zone, correlation, ct, retry: () => BookAppointmentAsync(userName, request, correlation, ct));

            return await SendAppointmentAsync(claim.Row, resourceId, start, end, zone, correlation, ct);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw _gw.Translate(ex, correlation);
        }
    }

    private static bool TryParseWithOffset(string? raw, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(raw, @"(Z|[+-]\d\d:?\d\d)$")) return false;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private async Task<(Availability Availability, int? ResourceId)> FindFreeTrainerAsync(
        AppointmentBookingRequest request, SessionType type, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = TimeZoneInfo.ConvertTime(start, zone).Date;
        var needsResource = type.ResourceRequired == true;
        for (var page = 0; page < 10; page++)
        {
            var offset = page * PageSize;
            var capture = new OffsetCapture();
            var response = await _gw.StaffAsync((auth, token) => _gw.Client.AppointmentApi.GetBookableItems(new ReqAppointment.GetBookableItemsOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestStartDate = DateParam(day),
                RequestEndDate = DateParam(day.AddDays(1)),
                RequestLocationIds = request.LocationId is int l ? [l] : null,
                RequestStaffIds = request.StaffId is long s ? [s] : null,
                RequestIncludeResourceAvailability = needsResource ? true : null,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, capture.Options, token), ct);

            foreach (var a in response.Availabilities ?? [])
            {
                if (a.StartDateTime is not DateTimeOffset a0 || a.Staff?.Id is null || a.Location?.Id is null) continue;
                var aStart = SiteClock.FromProvider(a0, capture.Label, zone);
                var aLast = a.BookableEndDateTime is DateTimeOffset b ? SiteClock.FromProvider(b, capture.Label, zone)
                    : a.EndDateTime is DateTimeOffset e ? SiteClock.FromProvider(e, capture.Label, zone).AddMinutes(-(end - start).TotalMinutes) : aStart;
                if (start < aStart || start > aLast) continue;
                if (request.StaffId is long wantStaff && a.Staff.Id != wantStaff) continue;
                if (request.LocationId is int wantLoc && a.Location.Id != wantLoc) continue;
                if (!needsResource) return (a, null);
                var res = a.ResourceAvailabilities?.FirstOrDefault(r => r.ResourceId is not null && r.StartDateTime is DateTimeOffset rs && r.EndDateTime is DateTimeOffset re
                    && SiteClock.FromProvider(rs, capture.Label, zone) <= start && SiteClock.FromProvider(re, capture.Label, zone) >= end);
                if (res?.ResourceId is int rid) return (a, rid);
            }
            var total = response.PaginationResponse?.TotalResults ?? 0;
            if ((response.Availabilities?.Count ?? 0) == 0 || offset + PageSize >= total)
                throw new StudioException(409, "No trainer is free at that time.");
        }
        throw new StudioException(503, "The studio's availability could not be fully read.");
    }

    private static string PartnerReference(StudioBooking row) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{row.ClaimKey}#{row.Generation}")))[..24];

    private async Task<StudioBookingResponse> SendAppointmentAsync(StudioBooking row, int? resourceId, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone, string correlation, CancellationToken ct)
    {
        try
        {
            var response = await _gw.StaffAsync((auth, token) => _gw.Client.AppointmentApi.AddAppointment(new ReqAppointment.AddAppointmentOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                Body = new AddAppointmentRequest
                {
                    ClientId = row.MindbodyClientId,
                    LocationId = row.LocationId!.Value,
                    SessionTypeId = row.TargetId,
                    StaffId = row.StaffId,
                    StartDateTime = ProviderWall(start),
                    EndDateTime = ProviderWall(end),
                    ResourceIds = resourceId is int r ? [r] : null,
                    ApplyPayment = false,
                    PartnerExternalId = PartnerReference(row),
                    SendEmail = false,
                },
            }, cancellationToken: token), ct);

            if (response.Appointment?.Id is long id)
            {
                await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                _log.LogInformation("Appointment booked: user={User} sessionType={Type} booking={Booking} result=created", row.UserName, row.TargetId, id);
                return ToResponse(row, zone, false);
            }
            return await SettleAppointmentAsync(row, zone, correlation, new StudioException(503, "The studio did not confirm the booking."));
        }
        catch (Exception ex) when (ex is not StudioException && StudioGateway.IsClientRefusal(ex))
        {
            // R3: an identical appointment already exists (our own earlier attempt): answer with it.
            var appt = await FindAppointmentAsync(row, ct);
            if (appt?.Id is long id && !IsCancelled(appt.Status))
            {
                _log.LogWarning("Appointment already booked at the studio; answering with {Booking} Correlation={Correlation}", id, correlation);
                await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                return ToResponse(row, zone, true);
            }
            await ReleaseAsync(row);
            throw _gw.Translate(ex, correlation);
        }
        catch (Exception ex) when (ex is not StudioException && StudioGateway.IsUnknownOutcome(ex))
        {
            return await SettleAppointmentAsync(row, zone, correlation, _gw.Translate(ex, correlation));
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            await ReleaseAsync(row);
            throw _gw.Translate(ex, correlation);
        }
    }

    /// <summary>The value sent as a time: the SDK writes a DateTimeOffset as UTC, so the studio's wall clock is carried as the UTC digits.</summary>
    private static DateTimeOffset ProviderWall(DateTimeOffset siteInstant) => new(DateTime.SpecifyKind(siteInstant.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    private async Task<StudioBookingResponse> SettleAppointmentAsync(StudioBooking row, TimeZoneInfo zone, string correlation, StudioException original)
    {
        try
        {
            var appt = await FindAppointmentAsync(row, CancellationToken.None);
            if (appt?.Id is long id && !IsCancelled(appt.Status))
            {
                _log.LogWarning("Appointment booking settled by re-read: booking {Booking} Correlation={Correlation}", id, correlation);
                await SetStatusAsync(row, StudioBooking.Booked, id, CancellationToken.None);
                return ToResponse(row, zone, false);
            }
            await ReleaseAsync(row);
            throw new StudioException(503, "The booking could not be completed; please try again.", original);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            _log.LogError(ex, "Appointment outcome unknown, left for the next attempt to settle. Correlation={Correlation}", correlation);
            await SetStatusAsync(row, StudioBooking.Unknown, null, CancellationToken.None);
            throw new StudioException(503, "The booking outcome is being confirmed; please retry.", ex);
        }
    }

    private async Task<Appointment?> FindAppointmentAsync(StudioBooking row, CancellationToken ct)
    {
        var date = DateTime.ParseExact(row.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var capture = new OffsetCapture();
        var response = await _gw.StaffAsync((auth, token) => _gw.Client.AppointmentApi.GetStaffAppointments(new ReqAppointment.GetStaffAppointmentsOperationRequest
        {
            SiteId = Site,
            Authorization = auth,
            RequestClientId = row.MindbodyClientId,
            RequestStartDate = DateParam(date),
            RequestEndDate = DateParam(date.AddDays(1)),   // the studio's end bound excludes the end day
            RequestLimit = PageSize,
            RequestOffset = 0,
        }, capture.Options, token), ct);
        if ((response.Appointments?.Count ?? 0) >= PageSize && (response.PaginationResponse?.TotalResults ?? 0) > PageSize)
            throw new StudioException(503, "The client's appointments could not be fully read.");
        var reference = PartnerReference(row);
        if (row.ProviderBookingId is not null)
            return response.Appointments?.FirstOrDefault(a => a.Id == row.ProviderBookingId);

        // not yet known by id: our reference, or failing that the same session type, trainer and start
        var zone = await _clock.ZoneAsync(ct);
        return response.Appointments?.FirstOrDefault(a => a.PartnerExternalId == reference && !IsCancelled(a.Status))
               ?? response.Appointments?.FirstOrDefault(a => !IsCancelled(a.Status) && a.SessionTypeId == row.TargetId && a.StaffId == row.StaffId
                   && a.StartDateTime is DateTimeOffset st && SiteClock.FromProvider(st, capture.Label, zone).UtcDateTime == row.StartUtc);
    }

    // ------------------------------------------------------------------ Feature 4: cancel

    public Task CancelClassBookingAsync(string userName, long bookingId, string correlation, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBooking.KindClass, correlation, ct);

    public Task CancelAppointmentBookingAsync(string userName, long bookingId, string correlation, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBooking.KindAppointment, correlation, ct);

    private async Task CancelAsync(string userName, long bookingId, string kind, string correlation, CancellationToken ct)
    {
        try
        {
            // only a booking this application recorded for THIS shopper; anything else is "not found" (ids are not probeable)
            var row = await _db.StudioBookings
                .Where(b => b.UserName == userName && b.Kind == kind && b.ProviderBookingId == bookingId)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (row is null) throw new StudioException(404, "Booking not found.");
            if (row.Status == StudioBooking.Cancelled) return;                    // repeated DELETE: already done
            if (row.Status is StudioBooking.Pending or StudioBooking.Unknown) throw new StudioException(409, "This booking is still being confirmed.");

            var previous = row.Status;
            try
            {
                await SetStatusAsync(row, StudioBooking.Cancelling, null, ct);    // claim: concurrency token on Version
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new StudioException(409, "This booking is being cancelled; please retry in a moment.");
            }

            try
            {
                if (kind == StudioBooking.KindClass) await SendClassCancelAsync(row, correlation, ct);
                else await SendAppointmentCancelAsync(row, correlation, ct);
                await SetStatusAsync(row, StudioBooking.Cancelled, null, CancellationToken.None);
                _log.LogInformation("Booking cancelled: user={User} kind={Kind} booking={Booking}", userName, kind, bookingId);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                // not cancelled and the failure is definite: the booking stays as it was; an unknown outcome stays Cancelling
                if (!StudioGateway.IsUnknownOutcome(ex)) await SetStatusAsync(row, previous, null, CancellationToken.None);
                throw;
            }
            catch (StudioException)
            {
                await SetStatusAsync(row, previous, null, CancellationToken.None);
                throw;
            }
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw _gw.Translate(ex, correlation);
        }
    }

    private async Task SendClassCancelAsync(StudioBooking row, string correlation, CancellationToken ct)
    {
        try
        {
            await _gw.StaffAsync((auth, token) => _gw.Client.ClassApi.RemoveClientFromClass(new ReqClass.RemoveClientFromClassOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = row.TargetId,
                    ClientId = row.MindbodyClientId,
                    VisitId = row.ProviderBookingId is long v && v <= int.MaxValue ? (int)v : null,
                    SendEmail = false,
                },
            }, cancellationToken: token), ct);
        }
        catch (Exception ex) when (ex is not StudioException && (StudioGateway.IsClientRefusal(ex) || StudioGateway.IsUnknownOutcome(ex)))
        {
            // R4 / unknown outcome: the visit is gone or already cancelled = done; otherwise the refusal stands.
            VisitWithWaitlistInfo? visit;
            try { visit = await FindClassVisitAsync(row, CancellationToken.None, exact: true); }
            catch (Exception reread) when (reread is not StudioException)
            {
                if (StudioGateway.IsUnknownOutcome(ex)) throw;
                throw _gw.Translate(ex, correlation);
            }
            if (visit is null || IsCancelled(visit.AppointmentStatus))
            {
                _log.LogWarning("Class cancel settled by re-read (already cancelled) Correlation={Correlation}", correlation);
                return;
            }
            throw;
        }
    }

    private async Task SendAppointmentCancelAsync(StudioBooking row, string correlation, CancellationToken ct)
    {
        try
        {
            await _gw.StaffAsync((auth, token) => _gw.Client.AppointmentApi.UpdateAppointment(new ReqAppointment.UpdateAppointmentOperationRequest
            {
                SiteId = Site,
                Authorization = auth,
                Body = new UpdateAppointmentRequest { AppointmentId = row.ProviderBookingId!.Value, Execute = "cancel", SendEmail = false },
            }, cancellationToken: token), ct);
        }
        catch (Exception ex) when (ex is not StudioException && (StudioGateway.IsClientRefusal(ex) || StudioGateway.IsUnknownOutcome(ex)))
        {
            // R5 / unknown outcome: already cancelled = done.
            Appointment? appt;
            try { appt = await FindAppointmentAsync(row, CancellationToken.None); }
            catch (Exception reread) when (reread is not StudioException)
            {
                if (StudioGateway.IsUnknownOutcome(ex)) throw;
                throw _gw.Translate(ex, correlation);
            }
            if (appt is null || IsCancelled(appt.Status))
            {
                _log.LogWarning("Appointment cancel settled by re-read (already cancelled) Correlation={Correlation}", correlation);
                return;
            }
            throw;
        }
    }

    // ------------------------------------------------------------------ Feature 5: trainers (admin)

    public async Task<AdminTrainerListResponse> ListTrainersAsync(string correlation, CancellationToken ct)
    {
        try
        {
            var byId = new Dictionary<long, AdminTrainerDto>();
            var complete = true;
            foreach (var filter in new[] { "AppointmentInstructor", "ClassInstructor" })
            {
                var finished = false;
                for (var page = 0; page < 20 && !finished; page++)
                {
                    var offset = page * PageSize;
                    var response = await _gw.StaffAsync((auth, token) => _gw.Client.StaffApi.GetStaff(new ReqStaff.GetStaffOperationRequest
                    {
                        SiteId = Site,
                        Authorization = auth,
                        RequestFilters = [filter],
                        RequestLimit = PageSize,
                        RequestOffset = offset,
                    }, cancellationToken: token), ct);
                    var batch = response.StaffMembers ?? [];
                    foreach (var s in batch)
                    {
                        if (s.Id is not long id || byId.ContainsKey(id)) continue;
                        byId[id] = new AdminTrainerDto(id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.ImageUrl, s.Bio, s.Email, s.HomePhone,
                            s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.AppointmentInstructor, s.ClassTeacher);
                    }
                    var total = response.PaginationResponse?.TotalResults ?? 0;
                    finished = batch.Count == 0 || offset + PageSize >= total;
                    if (!finished && page == 19) complete = false;
                }
            }
            return new AdminTrainerListResponse(complete, byId.Count, byId.Values.OrderBy(t => t.LastName).ThenBy(t => t.FirstName).ToList());
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw _gw.Translate(ex, correlation);
        }
    }
}
