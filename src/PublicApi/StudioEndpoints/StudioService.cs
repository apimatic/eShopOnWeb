using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features. Every public method is bounded by one total budget and answers with a 4xx <see cref="StudioException"/> when it cannot act.</summary>
public class StudioService
{
    private static readonly TimeSpan Budget = StudioServiceCollectionExtensions.RequestBudget;
    private const int MaxClassRangeDays = 31;
    private const int MaxSlotRangeDays = 62;
    private const int ClassLookupDays = 90;

    private readonly MindbodyGateway _gateway;
    private readonly StudioClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, StudioClaimStore claims, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    public static string OwnerKey(string userName) => userName.Trim().ToUpperInvariant();

    // ================================================================== 1. classes

    public Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct) => Bounded(async (token, _) =>
    {
        var zone = await _gateway.GetSiteZoneAsync(token);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

        var start = ParseDay(from, "from") ?? today;
        var end = ParseDay(to, "to") ?? start.AddDays(7);
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays) throw StudioException.BadRequest($"The range may cover at most {MaxClassRangeDays} days.");

        var page = await _gateway.GetClassesAsync(Noon(start, zone), Noon(end, zone), null, schedulingWindow: true, token);
        var now = DateTimeOffset.UtcNow;

        var classes = page.Items
            .Where(c => IsAttendable(c, zone, now, requireWindow: true))
            .Select(c => ToDto(c, zone))
            .Where(c => DateOnly.FromDateTime(c.StartTime.DateTime) >= start && DateOnly.FromDateTime(c.StartTime.DateTime) <= end)
            .OrderBy(c => c.StartTime)
            .ToList();

        return new ClassListResponse(classes, start, end, page.Truncated, page.Total);
    }, ct);

    // ================================================================== 2. session times

    public Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, string? from, string? to, CancellationToken ct) => Bounded(async (token, _) =>
    {
        if (sessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        var zone = await _gateway.GetSiteZoneAsync(token);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

        var start = ParseDay(from, "from") ?? today;
        var end = ParseDay(to, "to") ?? start;
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxSlotRangeDays) throw StudioException.BadRequest($"The range may cover at most {MaxSlotRangeDays} days.");

        var type = await RequireSessionTypeAsync(sessionTypeId, token);
        var length = SessionLength(type);
        var times = await GetIncrementsAsync(sessionTypeId, token);

        var now = DateTimeOffset.UtcNow;
        var slots = new List<SlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time), DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(wall)) continue; // skipped by a DST change
                var startAt = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                if (startAt <= now) continue;
                slots.Add(new SlotDto(startAt, TimeZoneInfo.ConvertTime(startAt.AddMinutes(length), zone)));
            }
        }

        return new SlotListResponse(sessionTypeId, type.Name, slots.OrderBy(s => s.StartTime).ToList(), Truncated: false);
    }, ct);

    // ================================================================== 3. book

    public Task<BookingResponse> BookClassAsync(string userName, BookClassRequest request, CancellationToken ct) => Bounded(async (token, deadline) =>
    {
        if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        var zone = await _gateway.GetSiteZoneAsync(token);
        var owner = OwnerKey(userName);

        var cls = await FindClassAsync(request.ClassId, zone, requireWindow: true, token);
        var clientId = await EnsureClientAsync(userName, owner, request, token, deadline);
        return await BookClassCoreAsync(owner, clientId, cls, zone, ct, token, deadline);
    }, ct);

    public Task<BookingResponse> AdminBookClassAsync(string? shopper, int classId, CancellationToken ct) => Bounded(async (token, deadline) =>
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required.");
        if (classId <= 0) throw StudioException.BadRequest("classId is required.");
        var zone = await _gateway.GetSiteZoneAsync(token);
        var owner = OwnerKey(shopper);

        var link = await _claims.FindAsync(ClientKey(owner), token);
        if (link is not { State: StudioClaimState.Done } || string.IsNullOrEmpty(link.MindbodyClientId))
        {
            throw StudioException.Unprocessable("The shopper is not a studio client yet: the studio's new-client details are collected with the shopper's own first booking.");
        }

        var cls = await FindClassAsync(classId, zone, requireWindow: false, token);
        return await BookClassCoreAsync(owner, link.MindbodyClientId, cls, zone, ct, token, deadline);
    }, ct);

    public Task<BookingResponse> BookAppointmentAsync(string userName, BookAppointmentRequest request, CancellationToken ct) => Bounded(async (token, deadline) =>
    {
        if (request.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.LocationId <= 0) throw StudioException.BadRequest("locationId is required.");
        if (request.StartTime == default) throw StudioException.BadRequest("startTime is required (ISO-8601 date-time with its UTC offset).");

        var zone = await _gateway.GetSiteZoneAsync(token);
        var owner = OwnerKey(userName);
        var local = TimeZoneInfo.ConvertTime(request.StartTime, zone);
        if (local <= DateTimeOffset.UtcNow) throw StudioException.Unprocessable("startTime is in the past.");

        // The session type and location must be ones the studio offers; the time one of its session times AND truly bookable.
        var type = await RequireSessionTypeAsync(request.SessionTypeId, token);
        var length = SessionLength(type);
        var locations = await _gateway.GetLocationsAsync(token);
        if (locations.Truncated && !locations.Items.Any(l => l.Id == request.LocationId)) throw new StudioException(503, "The studio's locations could not be verified.");
        if (!locations.Items.Any(l => l.Id == request.LocationId)) throw StudioException.Unprocessable("locationId is not one of the studio's locations.");

        var increments = await GetIncrementsAsync(request.SessionTypeId, token);
        if (!increments.Contains(local.TimeOfDay)) throw StudioException.Unprocessable("startTime is not one of the session's start times.");

        var day = DateOnly.FromDateTime(local.DateTime);
        var availability = await _gateway.GetBookableItemsAsync(request.SessionTypeId, request.LocationId, Noon(day, zone), Noon(day, zone), token);
        // Every trainer the studio lists as free at that time (or the one asked for), in the studio's order.
        var candidates = availability.Items
            .Where(a => a.Staff?.Id is not null && (request.StaffId is null || a.Staff.Id == request.StaffId) &&
                        a.StartDateTime is not null && a.StartDateTime.Value.DateTime <= local.DateTime &&
                        local.DateTime <= (a.BookableEndDateTime ?? a.EndDateTime?.AddMinutes(-length) ?? a.StartDateTime.Value).DateTime)
            .Select(a => a.Staff!.Id!.Value)
            .Distinct()
            .ToList();
        if (candidates.Count == 0)
        {
            if (availability.Truncated) throw new StudioException(503, "The studio's availability could not be fully read; try again.");
            throw StudioException.Unprocessable("No trainer is free at that time.");
        }

        var clientId = await EnsureClientAsync(userName, owner, request, token, deadline);
        var startUtc = local.ToUniversalTime();
        var endUtc = startUtc.AddMinutes(length);

        StudioException? refused = null;
        foreach (var staffId in candidates)
        {
            var key = $"{StudioClaimKind.Appointment}:{clientId}:{request.SessionTypeId}:{staffId}:{startUtc:yyyyMMddTHHmmZ}";
            var acq = await _claims.AcquireAsync(key, StudioClaimKind.Appointment, owner, c =>
            {
                c.MindbodyClientId = clientId; c.SessionTypeId = request.SessionTypeId; c.LocationId = request.LocationId;
                c.StaffId = staffId; c.StartUtc = startUtc; c.EndUtc = endUtc;
            }, deadline, token);

            try
            {
                return await RunClaimedAsync(acq, StudioClaimState.Done, StudioClaimState.Released, "booked", zone, ct, token,
                    reconcile: async t =>
                    {
                        var existing = await _gateway.GetAppointmentsAsync(clientId, null, Noon(day, zone), Noon(day, zone), t);
                        var match = existing.Items.FirstOrDefault(a => a.SessionTypeId == request.SessionTypeId && a.StaffId == staffId &&
                            a.StartDateTime?.DateTime == local.DateTime && !IsCancelled(a));
                        if (match is not null) return Found(c => c.MindbodyAppointmentId = match.Id);
                        return existing.Truncated ? null : NotFound;
                    },
                    write: async t =>
                    {
                        var appt = await _gateway.AddAppointmentAsync(new AddAppointmentRequest
                        {
                            ClientId = clientId, LocationId = request.LocationId, SessionTypeId = request.SessionTypeId,
                            StaffId = staffId, StartDateTime = StudioWallClock(local),
                        }, t);
                        return c => c.MindbodyAppointmentId = appt.Id;
                    });
            }
            catch (StudioException ex) when (ex.Status == 422 && request.StaffId is null)
            {
                // The studio refused this trainer for that time (its availability list is not a promise): try the next one.
                refused = ex;
            }
        }

        throw refused ?? StudioException.Unprocessable("No trainer is free at that time.");
    }, ct);

    private async Task<BookingResponse> BookClassCoreAsync(string owner, string clientId, Class cls, TimeZoneInfo zone, CancellationToken reqCt, CancellationToken token, DateTimeOffset deadline)
    {
        var classId = cls.Id!.Value;
        var startUtc = ToInstant(cls.StartDateTime!.Value, zone).ToUniversalTime();
        var endUtc = (cls.EndDateTime is { } e ? ToInstant(e, zone) : ToInstant(cls.StartDateTime.Value, zone).AddHours(1)).ToUniversalTime();
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(startUtc, zone).DateTime);
        var key = $"{StudioClaimKind.Class}:{clientId}:{classId}";

        var acq = await _claims.AcquireAsync(key, StudioClaimKind.Class, owner, c =>
        {
            c.MindbodyClientId = clientId; c.ClassId = classId; c.StartUtc = startUtc; c.EndUtc = endUtc;
            c.LocationId = cls.Location?.Id;
        }, deadline, token);

        return await RunClaimedAsync(acq, StudioClaimState.Done, StudioClaimState.Released, "booked", zone, reqCt, token,
            reconcile: async t =>
            {
                var visits = await _gateway.GetClientScheduleAsync(clientId, Noon(day, zone), Noon(day, zone), t);
                var match = visits.Items.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
                if (match is not null) return Found(c => c.MindbodyVisitId = match.Id);
                return visits.Truncated ? null : NotFound;
            },
            write: async t =>
            {
                var visit = await _gateway.AddClientToClassAsync(clientId, classId, t);
                return c => c.MindbodyVisitId = visit?.Id;
            });
    }

    // ================================================================== 4. cancel

    public Task<BookingResponse> CancelBookingAsync(string userName, string bookingId, bool appointment, CancellationToken ct) => Bounded(async (token, deadline) =>
    {
        var zone = await _gateway.GetSiteZoneAsync(token);
        var owner = OwnerKey(userName);
        var acq = await _claims.AcquireCancelAsync(bookingId, owner, appointment ? StudioClaimKind.Appointment : StudioClaimKind.Class, deadline, token);
        var claim = acq.Claim;

        var clientId = claim.MindbodyClientId!;
        var startUtc = claim.StartUtc ?? DateTimeOffset.UtcNow;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(startUtc, zone).DateTime);

        return await RunClaimedAsync(acq, StudioClaimState.Cancelled, StudioClaimState.Done, "cancelled", zone, ct, token,
            reconcile: async t =>
            {
                if (appointment)
                {
                    var found = await _gateway.GetAppointmentsAsync(clientId, new[] { (int)claim.MindbodyAppointmentId!.Value },
                        Noon(day.AddDays(-1), zone), Noon(day.AddDays(1), zone), t);
                    var appt = found.Items.FirstOrDefault(a => a.Id == claim.MindbodyAppointmentId);
                    if (appt is not null) return IsCancelled(appt) ? Found(_ => { }) : NotFound;
                    // A cancelled appointment drops out of the studio's listing: absent from a complete read means cancelled.
                    return found.Truncated ? null : Found(_ => { });
                }
                else
                {
                    var visits = await _gateway.GetClientScheduleAsync(clientId, Noon(day, zone), Noon(day, zone), t);
                    if (visits.Truncated) return null;
                    var stillBooked = visits.Items.Any(v => v.ClassId == claim.ClassId && v.LateCancelled != true);
                    return stillBooked ? NotFound : Found(_ => { });
                }
            },
            write: async t =>
            {
                if (appointment) await _gateway.CancelAppointmentAsync(claim.MindbodyAppointmentId!.Value, t);
                else await _gateway.RemoveClientFromClassAsync(clientId, claim.ClassId!.Value, claim.MindbodyVisitId, t);
                return _ => { };
            });
    }, ct);

    // ================================================================== 5. trainers

    public Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct) => Bounded(async (token, _) =>
    {
        var staff = await _gateway.GetStaffAsync(token);
        var trainers = staff.Items
            .Where(s => s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl))
            .ToList();
        return new TrainerListResponse(trainers, staff.Truncated, staff.Total);
    }, ct);

    // ================================================================== clients

    private static string ClientKey(string owner) => $"{StudioClaimKind.Client}:{owner}";

    /// <summary>The studio client of an eShop identity: created once, at the first booking, from the identity and the details given then.</summary>
    private async Task<string> EnsureClientAsync(string userName, string owner, StudioClientDetails details, CancellationToken token, DateTimeOffset deadline)
    {
        var key = ClientKey(owner);
        var existing = await _claims.FindAsync(key, token);
        if (existing is { State: StudioClaimState.Done } && !string.IsNullOrEmpty(existing.MindbodyClientId))
        {
            return existing.MindbodyClientId;
        }

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null);
        if (string.IsNullOrWhiteSpace(email)) throw StudioException.Unprocessable("The account has no email address, which the studio needs.");

        var add = await BuildNewClientAsync(details, email, token);

        var acq = await _claims.AcquireAsync(key, StudioClaimKind.Client, owner, _ => { }, deadline, token);
        if (acq.Outcome == AcquireOutcome.Settled && !string.IsNullOrEmpty(acq.Claim.MindbodyClientId)) return acq.Claim.MindbodyClientId;

        var claim = acq.Claim;
        try
        {
            // Find-or-create: a client with this name and email may already exist at the studio.
            var id = await FindClientIdAsync(add, token);
            if (id is null)
            {
                try
                {
                    id = (await _gateway.AddClientAsync(add, token)).Id;
                }
                catch (StudioException ex) when (ex.Status is >= 400 and < 500)
                {
                    // The create lost a race (or the client exists): that is what we wanted. Re-read by the same reference.
                    id = await FindClientIdAsync(add, token);
                    if (id is null) throw;
                }
                catch (Exception ex) when (ex is MindbodyUnknownOutcomeException or OperationCanceledException)
                {
                    // The create may have happened: settle by re-reading, never by reporting failure.
                    id = await FindClientIdAfterUnknownAsync(add);
                    if (id is null)
                    {
                        await _claims.SettleAsync(claim, StudioClaimState.Unknown);
                        throw new StudioException(503, "The studio did not confirm the new client yet; try again.", ex);
                    }
                }
            }

            if (string.IsNullOrEmpty(id)) throw new StudioException(502, "The studio did not return a client id.");
            await _claims.SettleAsync(claim, StudioClaimState.Done, c => c.MindbodyClientId = id);
            return id;
        }
        catch (StudioException) when (claim.State == StudioClaimState.Pending)
        {
            await _claims.SettleAsync(claim, StudioClaimState.Released);
            throw;
        }
    }

    private async Task<string?> FindClientIdAsync(AddClientRequest add, CancellationToken ct)
    {
        var found = await _gateway.FindClientAsync(add.FirstName, add.LastName, add.Email!, ct);
        return found.Items.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id))?.Id;
    }

    private async Task<string?> FindClientIdAfterUnknownAsync(AddClientRequest add)
    {
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { return await FindClientIdAsync(add, grace.Token); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException) { return null; }
    }

    private async Task<AddClientRequest> BuildNewClientAsync(StudioClientDetails d, string email, CancellationToken token)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need("firstName", d.FirstName); Need("lastName", d.LastName);
        if (d.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        Need("addressLine1", d.AddressLine1); Need("city", d.City); Need("state", d.State); Need("postalCode", d.PostalCode);
        Need("dateOfBirth", d.DateOfBirth); Need("mobilePhone", d.MobilePhone); Need("howHeard", d.HowHeard);
        if (missing.Count > 0)
        {
            throw StudioException.BadRequest("A first booking needs the studio's new-client details; missing: " + string.Join(", ", missing) + ".");
        }

        if (!DateOnly.TryParseExact(d.DateOfBirth!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth) ||
            birth > DateOnly.FromDateTime(DateTime.UtcNow) || birth.Year < 1900)
        {
            throw StudioException.BadRequest("dateOfBirth must be a past date as yyyy-MM-dd.");
        }

        var locations = await _gateway.GetLocationsAsync(token);
        var home = locations.Items.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (home is null) throw StudioException.Unprocessable("homeLocationId is not one of the studio's locations.");

        var referrals = await _gateway.GetReferralTypesAsync(token);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
        {
            throw StudioException.Unprocessable("howHeard must be one of: " + string.Join(", ", referrals) + ".");
        }

        var required = await _gateway.GetRequiredClientFieldsAsync(token);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        foreach (var field in required.Where(f => !known.Contains(f)))
        {
            _logger.LogWarning("The studio requires the client field {Field}, which the app does not collect", field);
        }

        return new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(), LastName = d.LastName!.Trim(), Email = email,
            AddressLine1 = d.AddressLine1!.Trim(), City = d.City!.Trim(), State = d.State!.Trim(), PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(), ReferredBy = referral,
            HomeLocation = new Location { Id = home.Id },
        };
    }

    // ================================================================== claimed writes

    private sealed record Reconciled(bool Found, Action<StudioClaim>? Record);
    private static readonly Reconciled NotFound = new(false, null);
    private static Reconciled Found(Action<StudioClaim> record) => new(true, record);

    /// <summary>
    /// claim (already taken) -> studio call -> record the result on the claim. A call whose answer was lost is settled by
    /// re-reading the studio; only when that cannot decide is the claim left <c>Unknown</c> and the answer <c>pending</c>.
    /// </summary>
    private async Task<BookingResponse> RunClaimedAsync(Acquisition acq, string doneState, string refusedState, string doneStatus, TimeZoneInfo zone,
        CancellationToken reqCt, CancellationToken token,
        Func<CancellationToken, Task<Reconciled?>> reconcile, Func<CancellationToken, Task<Action<StudioClaim>>> write)
    {
        if (acq.Outcome == AcquireOutcome.Settled) return ToResponse(acq.Claim, doneStatus, zone);
        var claim = acq.Claim;

        if (acq.Outcome == AcquireOutcome.WonAfterUnknown)
        {
            // A previous owner may have written: look before writing again.
            var before = await TryReconcileAsync(reconcile, token);
            if (before is null)
            {
                await _claims.SettleAsync(claim, StudioClaimState.Unknown);
                return ToResponse(claim, "pending", zone);
            }

            if (before.Found)
            {
                await _claims.SettleAsync(claim, doneState, before.Record);
                return ToResponse(claim, doneStatus, zone);
            }
        }

        try
        {
            var record = await write(token);
            await _claims.SettleAsync(claim, doneState, record);
            return ToResponse(claim, doneStatus, zone);
        }
        catch (StudioException)
        {
            // The studio refused: nothing was done, release the claim so the request can be made again.
            await _claims.SettleAsync(claim, refusedState);
            throw;
        }
        catch (Exception ex) when (ex is MindbodyUnknownOutcomeException || (ex is OperationCanceledException && !reqCt.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Studio write {Key} has an unknown outcome; re-reading", claim.Key);
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var after = await TryReconcileAsync(reconcile, grace.Token);
            if (after is null)
            {
                await _claims.SettleAsync(claim, StudioClaimState.Unknown);
                return ToResponse(claim, "pending", zone);
            }

            if (after.Found)
            {
                await _claims.SettleAsync(claim, doneState, after.Record);
                return ToResponse(claim, doneStatus, zone);
            }

            await _claims.SettleAsync(claim, refusedState);
            throw new StudioException(503, "The studio did not complete the request; please try again.", ex);
        }
        catch (OperationCanceledException)
        {
            // The caller went away mid-write: the outcome is unknown, the next request settles it.
            await _claims.SettleAsync(claim, StudioClaimState.Unknown);
            throw;
        }
    }

    private async Task<Reconciled?> TryReconcileAsync(Func<CancellationToken, Task<Reconciled?>> reconcile, CancellationToken ct)
    {
        try { return await reconcile(ct); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException or MindbodyUnknownOutcomeException)
        {
            _logger.LogWarning(ex, "Studio re-read could not settle a write");
            return null;
        }
    }

    private static BookingResponse ToResponse(StudioClaim c, string status, TimeZoneInfo zone) => new(
        c.PublicId, c.Kind == StudioClaimKind.Appointment ? "appointment" : "class", status, c.ClassId, c.SessionTypeId, c.LocationId, c.StaffId,
        c.StartUtc is { } s ? TimeZoneInfo.ConvertTime(s, zone) : null,
        c.EndUtc is { } e ? TimeZoneInfo.ConvertTime(e, zone) : null);

    // ================================================================== helpers

    private async Task<T> Bounded<T>(Func<CancellationToken, DateTimeOffset, Task<T>> body, CancellationToken requestAborted)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(Budget);
        var deadline = DateTimeOffset.UtcNow + Budget;
        try
        {
            return await body(budget.Token, deadline);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio service took too long to answer; please try again.");
        }
    }

    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo zone, bool requireWindow, CancellationToken token)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        var page = await _gateway.GetClassesAsync(Noon(today, zone), Noon(today.AddDays(ClassLookupDays), zone), new[] { classId }, requireWindow, token);
        var cls = page.Items.FirstOrDefault(c => c.Id == classId);
        if (cls is null) throw StudioException.NotFound("No such class" + (requireWindow ? " is open for booking." : " in the timetable."));
        if (cls.StartDateTime is null) throw new StudioException(502, "The studio returned a class without a start time.");
        if (!IsAttendable(cls, zone, DateTimeOffset.UtcNow, requireWindow))
        {
            if (cls.IsCanceled == true) throw StudioException.Conflict("The class is cancelled.");
            if (IsFull(cls)) throw StudioException.Conflict("The class is full.");
            throw StudioException.Unprocessable("The class is not open for booking.");
        }

        return cls;
    }

    private async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken token)
    {
        var types = await _gateway.GetSessionTypesAsync(onlineOnly: false, token);
        var type = types.Items.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null)
        {
            if (types.Truncated) throw new StudioException(503, "The studio's session types could not be verified.");
            throw StudioException.Unprocessable("sessionTypeId is not a session the studio offers.");
        }

        var kind = type.Type?.Value;
        if (kind is not null && !string.Equals(kind, "Appointment", StringComparison.OrdinalIgnoreCase))
        {
            throw StudioException.Unprocessable("That session type is not a one-to-one session.");
        }

        return type;
    }

    private static int SessionLength(SessionType type)
    {
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (length is null or <= 0) throw StudioException.Unprocessable("The studio has not set a length for that session type.");
        return length.Value;
    }

    private async Task<List<TimeSpan>> GetIncrementsAsync(int sessionTypeId, CancellationToken token)
    {
        var raw = await _gateway.GetSessionTimesAsync(sessionTypeId, token);
        var times = new List<TimeSpan>();
        foreach (var s in raw)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(dt.TimeOfDay);
            else _logger.LogWarning("Unreadable session time {Time} skipped", s);
        }

        return times.Distinct().OrderBy(t => t).ToList();
    }

    private static bool IsFull(Class c) =>
        (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) || (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity);

    private static bool IsAttendable(Class c, TimeZoneInfo zone, DateTimeOffset now, bool requireWindow)
    {
        if (c.Id is null || c.StartDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (requireWindow && c.IsAvailable == false) return false;
        if (ToInstant(c.StartDateTime.Value, zone) <= now) return false; // already started
        return !IsFull(c);
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var start = ToInstant(c.StartDateTime!.Value, zone);
        var end = c.EndDateTime is { } e ? ToInstant(e, zone) : start.AddHours(1);
        int? left = c.MaxCapacity is > 0 ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null;
        // Only the trainer's display name: never contact details, never other clients.
        var trainer = c.Staff?.DisplayName ?? c.Staff?.Name ?? ((c.Staff?.FirstName + " " + c.Staff?.LastName).Trim() is { Length: > 0 } n ? n : null);
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description, start, end,
            c.Location?.Id, c.Location?.Name, trainer, left);
    }

    /// <summary>
    /// The studio reports times as site-local wall-clock text without an offset. Read the wall-clock and give it the studio's
    /// offset for that instant (so DST changes are followed), whatever zone this host runs in.
    /// </summary>
    private static DateTimeOffset ToInstant(DateTimeOffset reported, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(reported.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// The studio reads a request time as an instant and then uses its clock reading as local time, so the studio's own wall-clock
    /// time is sent labelled with a zero offset (07:00 at the studio is "07:00+00:00").
    /// </summary>
    private static DateTimeOffset StudioWallClock(DateTimeOffset local) => new(DateTime.SpecifyKind(local.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    private static DateTimeOffset Noon(DateOnly day, TimeZoneInfo zone)
    {
        var wall = day.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateOnly? ParseDay(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return day;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date (yyyy-MM-dd).");
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status?.Value is "Cancelled" or "LateCancelled";
}
