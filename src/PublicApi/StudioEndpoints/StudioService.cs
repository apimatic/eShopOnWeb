using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features: classes, session times, booking, cancelling, trainers.</summary>
public class StudioService
{
    private const int MaxClassDays = 31;
    private const int MaxSlotDays = 62;
    private const int BookableClassDays = 60;
    private static readonly TimeSpan PendingFresh = TimeSpan.FromSeconds(45);

    private readonly StudioGateway _gw;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gateway, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger, TimeProvider clock)
    {
        _gw = gateway;
        _db = db;
        _users = users;
        _logger = logger;
        _clock = clock;
    }

    public static string ShopperKey(string userName) => userName.Trim().ToLowerInvariant();

    // ================================================================ 1. classes

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to)
    {
        var zone = await _gw.GetSiteZoneAsync();
        var today = SiteTime.Today(zone, _clock);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxClassDays)
            throw StudioException.BadRequest($"The range can cover at most {MaxClassDays} days.");

        var (classes, truncated) = await FetchClassesAsync(start, end, null);
        var now = _clock.GetUtcNow();
        var list = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
        foreach (var c in classes)
        {
            var span = ClassTimes(c, zone);
            if (span is null) continue;
            var (s, e) = span.Value;
            if (!IsAttendable(c, s, now, out _)) continue;
            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end) continue;
            list.Add((s, new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
                SiteTime.Iso(s), SiteTime.Iso(e), c.Location?.Id, c.Location?.Name,
                c.Staff?.DisplayName ?? c.Staff?.Name)));
        }
        return new StudioClassListResponse(list.OrderBy(x => x.Start).Select(x => x.Dto).ToList(), truncated);
    }

    private async Task<(List<Class> Items, bool Truncated)> FetchClassesAsync(DateOnly start, DateOnly end, int? classId)
    {
        var zone = await _gw.GetSiteZoneAsync();
        return await _gw.PageAsync<Class>(async (token, ct, limit, offset) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestClassIds = classId is null ? null : new[] { classId.Value },
                RequestStartDateTime = SiteTime.DateOnWire(start, zone),
                RequestEndDateTime = SiteTime.DateOnWire(end, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    private static (DateTimeOffset Start, DateTimeOffset End)? ClassTimes(Class c, TimeZoneInfo zone)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return null;
        return (SiteTime.FromWire(c.StartDateTime.Value, zone), SiteTime.FromWire(c.EndDateTime.Value, zone));
    }

    /// <summary>The one rule for "a class a shopper can attend", used by the list and by booking.</summary>
    private static bool IsAttendable(Class c, DateTimeOffset start, DateTimeOffset now, out string reason)
    {
        reason = string.Empty;
        if (c.IsCanceled == true) reason = "This class has been cancelled.";
        else if (c.Active == false || c.IsAvailable != true) reason = "This class is not open for booking.";
        else if (start <= now) reason = "This class has already started.";
        else if ((c.MaxCapacity > 0 && c.TotalBooked >= c.MaxCapacity) || (c.WebCapacity > 0 && c.WebBooked >= c.WebCapacity))
            reason = "This class is full.";
        return reason.Length == 0;
    }

    // ================================================================ 2. session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotDays)
            throw StudioException.BadRequest($"The range can cover at most {MaxSlotDays} days.");

        var zone = await _gw.GetSiteZoneAsync();
        var type = await ResolveSessionTypeAsync(sessionTypeId);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;
        var times = await GetGridAsync(sessionTypeId);

        var slots = new List<StudioSlotDto>();
        var seen = new HashSet<DateTimeOffset>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(t);
                var start = SiteTime.FromWall(wall, zone);
                if (!seen.Add(start)) continue;
                var end = SiteTime.FromWall(wall.AddMinutes(length), zone);
                slots.Add(new StudioSlotDto(SiteTime.Iso(start), SiteTime.Iso(end)));
            }
        }
        return new StudioSlotListResponse(sessionTypeId, slots);
    }

    private async Task<SessionType> ResolveSessionTypeAsync(int sessionTypeId)
    {
        var types = await _gw.GetSessionTypesAsync();
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == Type1.Appointment);
        if (type is null) throw StudioException.NotFound("That session type is not offered.");
        return type;
    }

    /// <summary>The start increments of a session type (times of day, not trainer availability).</summary>
    private async Task<List<TimeOnly>> GetGridAsync(int sessionTypeId)
    {
        var r = await _gw.CallAsync((token, ct) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: ct));
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? new List<string>();
        var result = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                result.Add(t);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                result.Add(TimeOnly.FromDateTime(dt.UtcDateTime));
        }
        return result.ToList();
    }

    // ================================================================ 3. studio client

    /// <summary>The store refusing a second claim: SQL Server raises DbUpdateException, the in-memory store an ArgumentException.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    /// <summary>Sign-up is sent without a user token: the header is removed, not sent empty.</summary>
    private static readonly MindbodyPublicApi.Core.RequestOptions NoUserToken = new()
    {
        Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null) },
    };

    private static string? EmailOf(string userName) => userName.Contains('@') ? userName.Trim() : null;

    /// <summary>The shopper's studio client, created once (with their first booking) from their eShop identity.</summary>
    private async Task<string> EnsureClientAsync(string userName, StudioProfileRequest? profile)
    {
        var key = ShopperKey(userName);
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == key, _gw.Ct);
        if (existing is { State: StudioClient.READY, MindbodyClientId: not null }) return existing.MindbodyClientId;

        var details = await ValidateProfileAsync(userName, profile);

        var row = new StudioClient { ShopperKey = key, State = StudioClient.CREATING, HomeLocationId = details.HomeLocationId };
        _db.StudioClients.Add(row);
        try
        {
            await _db.SaveChangesAsync(_gw.Ct);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(row).State = EntityState.Detached;
            var winner = await AwaitClientAsync(key);
            if (winner.Ready is not null) return winner.Ready;

            // A creation that never finished: settle it before creating anything.
            var found = await FindClientAsync(details.Email, details.FirstName, details.LastName);
            _db.ChangeTracker.Clear();
            var tracked = await _db.StudioClients.FirstAsync(c => c.ShopperKey == key, _gw.Ct);
            if (found is not null)
            {
                tracked.State = StudioClient.READY;
                tracked.MindbodyClientId = found;
                tracked.UpdatedUtc = DateTime.UtcNow;
                await _db.SaveChangesAsync(_gw.Ct);
                return found;
            }
            tracked.UpdatedUtc = DateTime.UtcNow;
            tracked.HomeLocationId = details.HomeLocationId;
            await _db.SaveChangesAsync(_gw.Ct);
            row = tracked;
        }

        try
        {
            var response = await _gw.CallAsync((token, ct) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new AddClientRequest
                {
                    FirstName = details.FirstName,
                    LastName = details.LastName,
                    Email = details.Email,
                    AddressLine1 = details.Profile.AddressLine1!.Trim(),
                    City = details.Profile.City!.Trim(),
                    State = details.Profile.State!.Trim(),
                    PostalCode = details.Profile.PostalCode!.Trim(),
                    BirthDate = SiteTime.DobOnWire(details.BirthDate),
                    MobilePhone = details.Profile.MobilePhone!.Trim(),
                    ReferredBy = details.HowHeard,
                    HomeLocation = new Location { Id = details.HomeLocationId },
                },
            }, NoUserToken, ct), write: true, staff: false);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioUnknownOutcomeException(new InvalidOperationException("AddClient returned no client id"));

            row.State = StudioClient.READY;
            row.MindbodyClientId = id;
            row.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(_gw.Ct);
            _logger.LogInformation("Studio client created for a shopper");
            return id;
        }
        catch (StudioUnknownOutcomeException)
        {
            // Settle the outcome here, before replying: the client may exist.
            string? found = null;
            try { found = await FindClientAsync(details.Email, details.FirstName, details.LastName); }
            catch (StudioException) { /* still unknown: the row stays Creating and is settled by the next request */ }
            if (found is null) throw;
            row.State = StudioClient.READY;
            row.MindbodyClientId = found;
            row.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(_gw.Ct);
            return found;
        }
        catch (StudioException)
        {
            // The studio refused: free the claim so the shopper can correct their details.
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<(string? Ready, bool Gone)> AwaitClientAsync(string key)
    {
        for (var i = 0; i < 20; i++)
        {
            var current = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == key, _gw.Ct);
            if (current is null) return (null, true);
            if (current is { State: StudioClient.READY, MindbodyClientId: not null }) return (current.MindbodyClientId, false);
            if (DateTime.UtcNow - current.UpdatedUtc > PendingFresh) return (null, false);
            await Task.Delay(500, _gw.Ct);
        }
        return (null, false);
    }

    private async Task<string?> FindClientAsync(string? email, string first, string last)
    {
        if (email is null) return null;
        var (clients, truncated) = await _gw.PageAsync<ClientWithSuspensionInfo>(async (token, ct, limit, offset) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestSearchText = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        });
        var match = clients.FirstOrDefault(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.FirstName, first, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.LastName, last, StringComparison.OrdinalIgnoreCase));
        if (match is null && truncated) throw new StudioException(503, "The studio could not verify your profile. Please try again.");
        return match?.Id;
    }

    private record ProfileDetails(StudioProfileRequest Profile, string FirstName, string LastName, string? Email,
        int HomeLocationId, DateOnly BirthDate, string HowHeard);

    private async Task<ProfileDetails> ValidateProfileAsync(string userName, StudioProfileRequest? p)
    {
        var missing = new List<string>();
        if (p is null) p = new StudioProfileRequest();
        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(p.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.HowHeard)) missing.Add("howHeard");
        if (missing.Count > 0)
            throw StudioException.Unprocessable(
                "Your first booking needs your studio details. Missing: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(p.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob) ||
            dob > DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime) || dob.Year < 1900)
            throw StudioException.Unprocessable("dateOfBirth must be a past date written yyyy-MM-dd.");

        var locations = await _gw.GetLocationsAsync();
        if (!locations.Any(l => l.Id == p.HomeLocationId))
            throw StudioException.Unprocessable("homeLocationId is not one of the studio's locations.");

        var referrals = await _gw.GetReferralTypesAsync();
        var how = referrals.FirstOrDefault(r => string.Equals(r, p.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (how is null)
            throw StudioException.Unprocessable("howHeard must be one of: " + string.Join(", ", referrals) + ".");

        var email = EmailOf(userName);
        var local = (email ?? userName).Split('@')[0];
        var first = string.IsNullOrWhiteSpace(p.FirstName) ? local : p.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(p.LastName) ? "Shopper" : p.LastName.Trim();
        return new ProfileDetails(p, first, last, email, p.HomeLocationId!.Value, dob, how);
    }

    // ================================================================ booking claims

    private enum Claim { Won, Replay, Reconcile }

    /// <summary>
    /// Takes the application-side claim for a booking or cancellation before Mindbody is called. The
    /// composite primary key refuses the second claim; what the loser does depends on the row's state.
    /// </summary>
    private async Task<(Claim Result, StudioBooking Row)> ClaimAsync(string shopper, string kind, string reference,
        DateTimeOffset? start, DateTimeOffset? end)
    {
        var key = ShopperKey(shopper);
        var row = new StudioBooking
        {
            ShopperKey = key, Kind = kind, Reference = reference, State = StudioBooking.PENDING,
            StartUtc = start?.UtcDateTime, EndUtc = end?.UtcDateTime,
        };
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync(_gw.Ct);
            return (Claim.Won, row);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(row).State = EntityState.Detached;
        }

        for (var i = 0; i < 24; i++)
        {
            var existing = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.ShopperKey == key && b.Kind == kind && b.Reference == reference, _gw.Ct);
            if (existing is null) return await ClaimAsync(shopper, kind, reference, start, end);

            if (existing.State == StudioBooking.BOOKED) return (Claim.Replay, existing);

            var fresh = DateTime.UtcNow - existing.UpdatedUtc < PendingFresh;
            if (existing.State == StudioBooking.PENDING && fresh)
            {
                _db.Entry(existing).State = EntityState.Detached;
                await Task.Delay(500, _gw.Ct);
                continue;
            }

            var outcome = existing.State == StudioBooking.RELEASED ? Claim.Won : Claim.Reconcile;
            existing.State = StudioBooking.PENDING;
            existing.UpdatedUtc = DateTime.UtcNow;
            existing.StartUtc = start?.UtcDateTime ?? existing.StartUtc;
            existing.EndUtc = end?.UtcDateTime ?? existing.EndUtc;
            existing.MindbodyBookingId = null;
            existing.Version = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(_gw.Ct);
                return (outcome, existing);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(existing).State = EntityState.Detached;
            }
        }
        throw StudioException.Conflict("This request is already being processed. Please try again shortly.");
    }

    private async Task SetStateAsync(StudioBooking row, string state, long? bookingId = null)
    {
        row.State = state;
        if (bookingId is not null) row.MindbodyBookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ================================================================ schedule reads

    private async Task<(List<VisitWithWaitlistInfo> Visits, bool Truncated)> ScheduleAsync(string clientId, DateOnly from, DateOnly to)
    {
        var zone = await _gw.GetSiteZoneAsync();
        return await _gw.PageAsync<VisitWithWaitlistInfo>(async (token, ct, limit, offset) =>
        {
            var r = await _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestClientId = clientId,
                RequestStartDate = SiteTime.DateOnWire(from, zone),
                RequestEndDate = SiteTime.DateOnWire(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
    }

    /// <summary>Mindbody reports AppointmentId 0 (not null) on a class visit.</summary>
    private static bool IsAppointment(VisitWithWaitlistInfo v) => v.AppointmentId is > 0;

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true ||
        v.AppointmentStatus == AppointmentStatus.Cancelled || v.AppointmentStatus == AppointmentStatus.LateCancelled;

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classStart, TimeZoneInfo zone)
    {
        var day = DateOnly.FromDateTime(classStart.DateTime);
        var (visits, truncated) = await ScheduleAsync(clientId, day, day);
        var hit = visits.FirstOrDefault(v => v.ClassId == classId && !IsAppointment(v) && !IsCancelled(v));
        if (hit is null && truncated) throw new StudioException(503, "The studio could not verify the booking. Please try again.");
        return hit;
    }

    // ================================================================ 3a. book a class

    public Task<StudioBookingResponse> BookClassAsync(string userName, ClassBookingRequest request) =>
        BookClassCoreAsync(userName, request.ClassId, null, request, admin: false);

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminClassBookingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("shopper is required.");
        var user = await _users.FindByNameAsync(request.Shopper.Trim());
        if (user?.UserName is null) throw StudioException.NotFound("That shopper does not exist.");
        DateOnly? day = null;
        if (!string.IsNullOrWhiteSpace(request.ClassDate))
        {
            if (!DateOnly.TryParseExact(request.ClassDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                throw StudioException.BadRequest("classDate must be written yyyy-MM-dd.");
            day = d;
        }
        return await BookClassCoreAsync(user.UserName, request.ClassId, day, null, admin: true);
    }

    private async Task<StudioBookingResponse> BookClassCoreAsync(string userName, int classId, DateOnly? classDay,
        StudioProfileRequest? profile, bool admin)
    {
        if (classId <= 0) throw StudioException.BadRequest("classId is required.");
        var zone = await _gw.GetSiteZoneAsync();

        string clientId;
        if (admin)
        {
            var existing = await _db.StudioClients.AsNoTracking()
                .FirstOrDefaultAsync(c => c.ShopperKey == ShopperKey(userName), _gw.Ct);
            if (existing is not { State: StudioClient.READY, MindbodyClientId: not null })
                throw StudioException.Unprocessable("That shopper has not set up their studio profile yet.");
            clientId = existing.MindbodyClientId;
        }
        else
        {
            var key = ShopperKey(userName);
            var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == key, _gw.Ct);
            clientId = existing is { State: StudioClient.READY, MindbodyClientId: not null }
                ? existing.MindbodyClientId
                : string.Empty;
        }

        // The class must be one the studio offers: found in the timetable and (for a shopper) attendable.
        var today = SiteTime.Today(zone, _clock);
        var from = classDay ?? today;
        var to = classDay ?? today.AddDays(admin ? MaxClassDays : BookableClassDays);
        var (found, truncated) = await FetchClassesAsync(from, to, classId);
        var cls = found.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
            throw truncated ? new StudioException(503, "The timetable could not be fully read. Please try again.")
                            : StudioException.NotFound("That class is not in the timetable.");
        var span = ClassTimes(cls, zone) ?? throw StudioException.NotFound("That class is not in the timetable.");
        if (!admin)
        {
            if (!IsAttendable(cls, span.Start, _clock.GetUtcNow(), out var reason))
                throw reason.Contains("full") ? StudioException.Conflict(reason) : StudioException.Unprocessable(reason);
        }

        if (clientId.Length == 0) clientId = await EnsureClientAsync(userName, profile);

        var (claim, row) = await ClaimAsync(userName, StudioBooking.KIND_CLASS, classId.ToString(CultureInfo.InvariantCulture),
            span.Start, span.End);
        if (claim == Claim.Replay) return ClassResponse(row, zone);

        if (claim == Claim.Reconcile)
        {
            var visit = await FindClassVisitAsync(clientId, classId, span.Start, zone);
            if (visit?.Id is not null)
            {
                await SetStateAsync(row, StudioBooking.BOOKED, visit.Id);
                return ClassResponse(row, zone);
            }
        }

        try
        {
            var response = await _gw.CallAsync((token, ct) => _gw.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    Authorization = token,
                    SiteId = _gw.SiteId,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, cancellationToken: ct), write: true);

            var visit = response.Visit;
            if (visit?.Id is null || visit.WaitlistEntryId is not null)
                throw StudioException.Conflict("The class could not be booked; it may be full.");
            await SetStateAsync(row, StudioBooking.BOOKED, visit.Id);
            _logger.LogInformation("Class {ClassId} booked, visit {VisitId}", classId, visit.Id);
            return ClassResponse(row, zone);
        }
        catch (StudioUnknownOutcomeException)
        {
            // Settle the outcome here: did the booking land?
            VisitWithWaitlistInfo? landed = null;
            try { landed = await FindClassVisitAsync(clientId, classId, span.Start, zone); }
            catch (StudioException)
            {
                await SetStateAsync(row, StudioBooking.UNKNOWN);
                throw;
            }
            if (landed?.Id is not null)
            {
                await SetStateAsync(row, StudioBooking.BOOKED, landed.Id);
                return ClassResponse(row, zone);
            }
            await SetStateAsync(row, StudioBooking.RELEASED);
            throw;
        }
        catch (StudioException)
        {
            await SetStateAsync(row, StudioBooking.RELEASED);
            throw;
        }
    }

    private static StudioBookingResponse ClassResponse(StudioBooking row, TimeZoneInfo zone) =>
        new(row.MindbodyBookingId ?? 0, "class", Format(row.StartUtc, zone), Format(row.EndUtc, zone));

    private static string Format(DateTime? utc, TimeZoneInfo zone) =>
        utc is null ? string.Empty
            : SiteTime.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc)), zone));

    // ================================================================ 3b. book a one-to-one session

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, AppointmentBookingRequest request)
    {
        if (request.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.LocationId <= 0) throw StudioException.BadRequest("locationId is required.");
        if (!DateTimeOffset.TryParse(request.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var asked) ||
            !(request.StartTime ?? string.Empty).Contains('T'))
            throw StudioException.BadRequest("startTime must be an ISO-8601 date-time with an offset.");

        var zone = await _gw.GetSiteZoneAsync();
        var type = await ResolveSessionTypeAsync(request.SessionTypeId);
        if (type.ResourceRequired == true)
            throw StudioException.Unprocessable("This session type needs a room or resource and cannot be booked here.");

        var locations = await _gw.GetLocationsAsync();
        if (!locations.Any(l => l.Id == request.LocationId))
            throw StudioException.Unprocessable("locationId is not one of the studio's locations.");

        var start = TimeZoneInfo.ConvertTime(asked, zone);
        if (start <= _clock.GetUtcNow()) throw StudioException.Unprocessable("That time has already passed.");
        var wall = start.DateTime;

        var grid = await GetGridAsync(request.SessionTypeId);
        if (!grid.Contains(TimeOnly.FromDateTime(wall)))
            throw StudioException.Unprocessable("That is not a time a session can start.");

        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;
        var end = SiteTime.FromWall(wall.AddMinutes(length), zone);

        // A trainer must actually be free: pick the one the studio's availability returns.
        var staffId = await FindFreeTrainerAsync(request, start, zone);

        var userKey = ShopperKey(userName);
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == userKey, _gw.Ct);
        var clientId = existing is { State: StudioClient.READY, MindbodyClientId: not null }
            ? existing.MindbodyClientId
            : await EnsureClientAsync(userName, request);

        var reference = string.Create(CultureInfo.InvariantCulture,
            $"{request.SessionTypeId}|{request.LocationId}|{start.ToUnixTimeSeconds()}");
        var (claim, row) = await ClaimAsync(userName, StudioBooking.KIND_APPOINTMENT, reference, start, end);
        if (claim == Claim.Replay) return AppointmentResponse(row, zone);

        if (claim == Claim.Reconcile)
        {
            var landed = await FindAppointmentAsync(clientId, start, request.LocationId, zone);
            if (landed?.AppointmentId is not null)
            {
                await SetStateAsync(row, StudioBooking.BOOKED, landed.AppointmentId);
                return AppointmentResponse(row, zone);
            }
        }

        try
        {
            var response = await _gw.CallAsync((token, ct) => _gw.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    Authorization = token,
                    SiteId = _gw.SiteId,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = request.LocationId,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = staffId,
                        StartDateTime = SiteTime.WallOnWire(start),
                        EndDateTime = SiteTime.WallOnWire(end),
                    },
                }, NoUserToken, ct), write: true, staff: false);

            var id = response.Appointment?.Id;
            if (id is null) throw new StudioUnknownOutcomeException(new InvalidOperationException("AddAppointment returned no id"));
            await SetStateAsync(row, StudioBooking.BOOKED, id);
            _logger.LogInformation("Appointment {AppointmentId} booked", id);
            return AppointmentResponse(row, zone);
        }
        catch (StudioUnknownOutcomeException)
        {
            VisitWithWaitlistInfo? landed = null;
            try { landed = await FindAppointmentAsync(clientId, start, request.LocationId, zone); }
            catch (StudioException)
            {
                await SetStateAsync(row, StudioBooking.UNKNOWN);
                throw;
            }
            if (landed?.AppointmentId is not null)
            {
                await SetStateAsync(row, StudioBooking.BOOKED, landed.AppointmentId);
                return AppointmentResponse(row, zone);
            }
            await SetStateAsync(row, StudioBooking.RELEASED);
            throw;
        }
        catch (StudioException)
        {
            await SetStateAsync(row, StudioBooking.RELEASED);
            throw;
        }
    }

    private static StudioBookingResponse AppointmentResponse(StudioBooking row, TimeZoneInfo zone) =>
        new(row.MindbodyBookingId ?? 0, "appointment", Format(row.StartUtc, zone), Format(row.EndUtc, zone));

    private async Task<long> FindFreeTrainerAsync(AppointmentBookingRequest request, DateTimeOffset start, TimeZoneInfo zone)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, truncated) = await _gw.PageAsync<Availability>(async (token, ct, limit, offset) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestSessionTypeIds = new[] { request.SessionTypeId },
                RequestLocationIds = new[] { request.LocationId },
                RequestStartDate = SiteTime.DateOnWire(day, zone),
                RequestEndDate = SiteTime.DateOnWire(day, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

        foreach (var a in items)
        {
            if (a.Staff?.Id is null || a.StartDateTime is null) continue;
            if (request.StaffId is not null && a.Staff.Id != request.StaffId) continue;
            var from = SiteTime.FromWire(a.StartDateTime.Value, zone);
            var lastStart = a.BookableEndDateTime is null
                ? (a.EndDateTime is null ? from : SiteTime.FromWire(a.EndDateTime.Value, zone))
                : SiteTime.FromWire(a.BookableEndDateTime.Value, zone);
            if (start >= from && start <= lastStart) return a.Staff.Id.Value;
        }
        throw truncated
            ? new StudioException(503, "Trainer availability could not be fully read. Please try again.")
            : StudioException.Conflict("No trainer is free at that time.");
    }

    private async Task<VisitWithWaitlistInfo?> FindAppointmentAsync(string clientId, DateTimeOffset start, int locationId, TimeZoneInfo zone)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (visits, truncated) = await ScheduleAsync(clientId, day, day);
        var hit = visits.FirstOrDefault(v => IsAppointment(v) && !IsCancelled(v) &&
                                             v.LocationId == locationId && v.StartDateTime is not null &&
                                             SiteTime.FromWire(v.StartDateTime.Value, zone) == start);
        if (hit is null && truncated) throw new StudioException(503, "The studio could not verify the booking. Please try again.");
        return hit;
    }

    // ================================================================ 4. cancel

    public Task<StudioCancelResponse> CancelClassAsync(string userName, long bookingId) => CancelAsync(userName, bookingId, appointment: false);

    public Task<StudioCancelResponse> CancelAppointmentAsync(string userName, long bookingId) => CancelAsync(userName, bookingId, appointment: true);

    private async Task<StudioCancelResponse> CancelAsync(string userName, long bookingId, bool appointment)
    {
        var key = ShopperKey(userName);
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == key, _gw.Ct);
        if (client is not { State: StudioClient.READY, MindbodyClientId: not null })
            throw StudioException.NotFound("Booking not found.");
        var clientId = client.MindbodyClientId;

        var zone = await _gw.GetSiteZoneAsync();
        var today = SiteTime.Today(zone, _clock);
        var cancelKind = appointment ? StudioBooking.KIND_APPOINTMENT_CANCEL : StudioBooking.KIND_CLASS_CANCEL;
        var reference = bookingId.ToString(CultureInfo.InvariantCulture);

        var visit = await FindOwnBookingAsync(clientId, bookingId, appointment, today);
        if (visit is null)
        {
            // Already cancelled by an earlier (resent) request?
            var done = await _db.StudioBookings.AsNoTracking().AnyAsync(b => b.ShopperKey == key && b.Kind == cancelKind &&
                b.Reference == reference && b.State == StudioBooking.BOOKED, _gw.Ct);
            if (done) return new StudioCancelResponse(bookingId, "cancelled");
            throw StudioException.NotFound("Booking not found.");
        }
        if (IsCancelled(visit)) return new StudioCancelResponse(bookingId, "cancelled");

        var (claim, row) = await ClaimAsync(userName, cancelKind, reference, null, null);
        if (claim == Claim.Replay) return new StudioCancelResponse(bookingId, "cancelled");

        try
        {
            if (appointment)
            {
                await _gw.CallAsync((token, ct) => _gw.Client.AppointmentApi.UpdateAppointment(
                    new UpdateAppointmentOperationRequest
                    {
                        Authorization = token,
                        SiteId = _gw.SiteId,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, NoUserToken, ct), write: true, staff: false);
            }
            else
            {
                await _gw.CallAsync((token, ct) => _gw.Client.ClassApi.RemoveClientFromClass(
                    new RemoveClientFromClassOperationRequest
                    {
                        Authorization = token,
                        SiteId = _gw.SiteId,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = visit.ClassId!.Value,
                            ClientId = clientId,
                            VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                        },
                    }, cancellationToken: ct), write: true);
            }
        }
        catch (StudioUnknownOutcomeException)
        {
            VisitWithWaitlistInfo? now = null;
            try { now = await FindOwnBookingAsync(clientId, bookingId, appointment, today); }
            catch (StudioException)
            {
                await SetStateAsync(row, StudioBooking.UNKNOWN);
                throw;
            }
            if (now is not null && !IsCancelled(now))
            {
                await SetStateAsync(row, StudioBooking.RELEASED);
                throw;
            }
        }
        catch (StudioException)
        {
            await SetStateAsync(row, StudioBooking.RELEASED);
            throw;
        }

        await SetStateAsync(row, StudioBooking.BOOKED, bookingId);
        await ReleaseBookingRowAsync(key, appointment, visit);
        _logger.LogInformation("Booking {BookingId} cancelled", bookingId);
        return new StudioCancelResponse(bookingId, "cancelled");
    }

    /// <summary>The caller's own booking with that id, or null (not theirs, not found, or the wrong kind).</summary>
    private async Task<VisitWithWaitlistInfo?> FindOwnBookingAsync(string clientId, long bookingId, bool appointment, DateOnly today)
    {
        var (visits, truncated) = await ScheduleAsync(clientId, today.AddDays(-1), today.AddDays(120));
        var hit = visits.FirstOrDefault(v => appointment
            ? IsAppointment(v) && v.AppointmentId == bookingId
            : !IsAppointment(v) && v.ClassId is > 0 && v.Id == bookingId);
        if (hit is null && truncated) throw new StudioException(503, "The studio could not verify the booking. Please try again.");
        return hit;
    }

    /// <summary>After a cancel, the booking claim is freed so the shopper can book that class again.</summary>
    private async Task ReleaseBookingRowAsync(string key, bool appointment, VisitWithWaitlistInfo visit)
    {
        if (appointment || visit.ClassId is null) return;
        var reference = visit.ClassId.Value.ToString(CultureInfo.InvariantCulture);
        var booking = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.ShopperKey == key && b.Kind == StudioBooking.KIND_CLASS && b.Reference == reference, CancellationToken.None);
        if (booking is not null) await SetStateAsync(booking, StudioBooking.RELEASED);
    }

    // ================================================================ 5. trainers (admin)

    public async Task<StudioTrainerListResponse> ListTrainersAsync()
    {
        var (staff, truncated) = await _gw.PageAsync<Staff>(async (token, ct, limit, offset) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var trainers = staff
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.MobilePhone,
                s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                s.Active, s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
        return new StudioTrainerListResponse(trainers, truncated);
    }
}
