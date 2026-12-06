using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio clients and bookings. Every write follows one order: claim in our own store (a primary key, so a second
/// caller is refused before it reaches Mindbody) -> Mindbody call -> record the result. A write whose outcome is
/// unknown is settled by re-reading Mindbody, never reported as a failure.
/// </summary>
public sealed class StudioBookingService
{
    /// <summary>An attempt older than the request budget can no longer be in flight.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan WaitStep = TimeSpan.FromMilliseconds(500);

    private readonly CatalogContext _db;
    private readonly StudioGateway _gateway;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, StudioGateway gateway, UserManager<ApplicationUser> users,
        ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _users = users;
        _logger = logger;
    }

    // ================================================================== the studio client of a shopper

    private async Task<StudioClientLink?> FindLink(string userName, CancellationToken ct) =>
        await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName && l.State == StudioClientLink.Linked, ct);

    private async Task<string> RequireLinkedClientId(string userName, CancellationToken ct) =>
        (await FindLink(userName, ct))?.MindbodyClientId
        ?? throw StudioException.Unprocessable($"'{userName}' is not yet a client of the studio; they have to make a first booking.");

    /// <summary>The Mindbody client of the shopper; created once, at the first booking, from the eShop identity.</summary>
    private async Task<string> EnsureClient(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var linked = await FindLink(userName, ct);
        if (linked?.MindbodyClientId is not null)
            return linked.MindbodyClientId;

        var request = await BuildNewClient(userName, details, ct);

        for (var attempt = 0; attempt < 40; attempt++)
        {
            var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == userName, ct);
            if (row is null)
            {
                row = new StudioClientLink { UserName = userName, State = StudioClientLink.Pending, CreatedUtc = _gateway.UtcNow.UtcDateTime };
                _db.StudioClientLinks.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();      // someone else claimed first: look again
                    continue;
                }
                return await CreateOrLinkClient(row, request, ct);
            }

            if (row.State == StudioClientLink.Linked && row.MindbodyClientId is not null)
                return row.MindbodyClientId;

            if (_gateway.UtcNow.UtcDateTime - row.CreatedUtc > StaleAfter)
            {
                // The attempt that claimed this is long gone: take it over.
                row.CreatedUtc = _gateway.UtcNow.UtcDateTime;
                row.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.ChangeTracker.Clear();
                    continue;
                }
                return await CreateOrLinkClient(row, request, ct);
            }

            _db.ChangeTracker.Clear();
            await Task.Delay(WaitStep, ct);       // another request is creating this client: wait for it
        }
        throw StudioException.Conflict("Your studio account is being set up; please try again.");
    }

    private async Task<AddClientRequest> BuildNewClient(string userName, StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? value, string name) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need(d?.FirstName, "firstName");
        Need(d?.LastName, "lastName");
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        Need(d?.StreetAddress, "streetAddress");
        Need(d?.City, "city");
        Need(d?.State, "state");
        Need(d?.PostalCode, "postalCode");
        if (d?.DateOfBirth is null) missing.Add("dateOfBirth");
        Need(d?.MobilePhone, "mobilePhone");
        Need(d?.ReferralSource, "referralSource");
        if (missing.Count > 0)
            throw StudioException.Unprocessable("A first booking needs the new-client details: " + string.Join(", ", missing) + ".");
        d = d!;

        if (d.DateOfBirth!.Value.Date >= _gateway.UtcNow.UtcDateTime.Date)
            throw StudioException.Unprocessable("dateOfBirth must be in the past.");

        var locations = await _gateway.GetLocations(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.Unprocessable($"The studio has no location {d.HomeLocationId}.");

        var referrals = await _gateway.GetReferralTypes(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.Unprocessable("referralSource must be one of: " + string.Join(", ", referrals) + ".");

        // Whatever else the studio insists on, and we do not collect, would be refused by Mindbody: say so now.
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var notCollected = (await _gateway.GetRequiredClientFields(ct)).Where(f => !collected.Contains(f)).ToList();
        if (notCollected.Count > 0)
            throw StudioException.Unprocessable("The studio requires details this app does not collect: " + string.Join(", ", notCollected) + ".");

        var user = await _users.FindByNameAsync(userName);
        if (string.IsNullOrWhiteSpace(user?.Email))
            throw StudioException.Unprocessable("Your eShop account has no email address, which the studio needs.");

        return new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = user.Email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = StudioGateway.DayParam(DateOnly.FromDateTime(d.DateOfBirth.Value), await _gateway.GetSiteTimeZone(ct)),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId },
        };
    }

    /// <summary>With the claim held: link an identical existing studio client, else create one.</summary>
    private async Task<string> CreateOrLinkClient(StudioClientLink claim, AddClientRequest request, CancellationToken ct)
    {
        string? clientId;
        try
        {
            clientId = await FindClientByIdentity(request, ct);
            if (clientId is null)
            {
                var created = await _gateway.Call(t => _gateway.Client.ClientApi.AddClient(new()
                {
                    SiteId = _gateway.SiteId,
                    Authorization = t,
                    Body = request,
                }, cancellationToken: ct), ct);
                clientId = created.Client?.Id;
            }
        }
        catch (SdkException ex)
        {
            if (!IsAmbiguous(ex))
            {
                await ReleaseClientClaim(claim);
                throw _gateway.Translate(ex);
            }
            // The create may have landed. Settle it by looking the client up.
            string? found;
            try { found = await FindClientByIdentity(request, ct); }
            catch (SdkException) { throw StudioException.Unavailable("Your studio account could not be confirmed; please repeat the request.", ex); }
            if (found is null)
            {
                await ReleaseClientClaim(claim);
                throw StudioException.Unavailable("The studio did not confirm your account; nothing was created, please try again.", ex);
            }
            clientId = found;
        }

        if (string.IsNullOrEmpty(clientId))
        {
            try { clientId = await FindClientByIdentity(request, ct); } catch (SdkException) { }
            if (string.IsNullOrEmpty(clientId))
                throw StudioException.Unavailable("The studio did not return your account; please repeat the request.");
        }

        claim.State = StudioClientLink.Linked;
        claim.MindbodyClientId = clientId;
        claim.Version++;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Shopper {User} linked to studio client {ClientId}", claim.UserName, clientId);
        return clientId;
    }

    private async Task<string?> FindClientByIdentity(AddClientRequest r, CancellationToken ct)
    {
        var (dups, truncated) = await _gateway.Walk(
            (limit, offset) => _gateway.Read(t => _gateway.Client.ClientApi.GetClientDuplicates(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = t,
                RequestFirstName = r.FirstName,
                RequestLastName = r.LastName,
                RequestEmail = r.Email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            x => x.ClientDuplicates, x => x.PaginationResponse?.TotalResults);
        if (truncated)
            throw StudioException.Unavailable("Could not search the studio's clients in full.");
        return dups.FirstOrDefault(c =>
            string.Equals(c.FirstName, r.FirstName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.LastName, r.LastName, StringComparison.OrdinalIgnoreCase)
            && c.Id is not null)?.Id;
    }

    private async Task ReleaseClientClaim(StudioClientLink claim)
    {
        try
        {
            _db.StudioClientLinks.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release the client claim of {User}; it expires on its own", claim.UserName);
        }
    }

    // ================================================================== classes

    public Task<StudioBookingResponse> BookClass(Guid correlationId, string userName, int classId, StudioClientDetails? details, bool byOperator, CancellationToken ct) =>
        _gateway.Bounded(async token =>
        {
            var clientId = byOperator ? await RequireLinkedClientId(userName, token) : await EnsureClient(userName, details, token);
            var key = classId.ToString();

            var done = await FindBooked(userName, StudioBooking.ClassKind, key, token);
            if (done is not null)
                return await ToResponse(correlationId, done, token);

            var site = await _gateway.GetSiteTimeZone(token);
            var cls = await FindClass(classId, token);
            if (cls is null || cls.Id is null || cls.StartDateTime is null || cls.EndDateTime is null
                || cls.IsCanceled == true || (!byOperator && cls.Active == false))
                throw StudioException.NotFound($"The studio offers no class {classId}.");
            var start = cls.StartDateTime.Value.DateTime;
            var end = cls.EndDateTime.Value.DateTime;
            if (StudioGateway.WithSiteOffset(end, site) <= _gateway.UtcNow)
                throw StudioException.Unprocessable("That class has already finished.");
            if (cls.MaxCapacity is not null && cls.TotalBooked is not null && cls.TotalBooked >= cls.MaxCapacity)
                throw StudioException.Conflict("That class is full.");

            Func<Task<long?>> findLive = () => FindLiveVisit(clientId, classId, null, start, token);
            var row = await Book(userName, StudioBooking.ClassKind, key, clientId,
                b => { b.ClassId = classId; b.StartLocal = start; b.EndLocal = end; },
                findLive,
                async () =>
                {
                    var added = await _gateway.Call(t => _gateway.Client.ClassApi.AddClientToClass(new()
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = t,
                        Body = new AddClientToClassRequest
                        {
                            ClientId = clientId,
                            ClassId = classId,
                            Waitlist = false,
                            BookAsDropIn = true,        // never enrol in a whole course by accident
                        },
                    }, cancellationToken: token), token);
                    if (added.Visit?.WaitlistEntryId is not null)
                        throw StudioException.Conflict("That class is full.");
                    return added.Visit?.Id;
                }, token);
            return await ToResponse(correlationId, row, token);
        }, ct);

    public Task<StudioCancelResponse> CancelClass(Guid correlationId, string userName, long bookingId, CancellationToken ct) =>
        _gateway.Bounded(token => Cancel(correlationId, userName, StudioBooking.ClassKind, bookingId,
            async row =>
            {
                var request = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId };
                if (bookingId is > 0 and <= int.MaxValue)
                    request = request with { VisitId = (int)bookingId };
                await _gateway.Call(t => _gateway.Client.ClassApi.RemoveClientFromClass(new()
                {
                    SiteId = _gateway.SiteId,
                    Authorization = t,
                    Body = request,
                }, cancellationToken: token), token);
            },
            async row =>
            {
                var live = await FindLiveVisit(row.MindbodyClientId, row.ClassId!.Value, bookingId, row.StartLocal!.Value, token);
                return live is not null;
            }, token), ct);

    private async Task<MindbodyPublicApi.Models.Class?> FindClass(int classId, CancellationToken ct)
    {
        var site = await _gateway.GetSiteTimeZone(ct);
        var today = await _gateway.SiteToday(ct);
        var response = await _gateway.Read(t => _gateway.Client.ClassApi.GetClasses(new()
        {
            SiteId = _gateway.SiteId,
            Authorization = t,
            RequestClassIds = [classId],
            RequestStartDateTime = StudioGateway.DayParam(today.AddDays(-1), site),
            RequestEndDateTime = StudioGateway.DayParam(today.AddDays(366), site),
            RequestSchedulingWindow = false,
            RequestHideCanceledClasses = false,
            RequestLimit = 10,
        }, cancellationToken: ct), ct);
        return response.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    /// <summary>The id of the client's live visit in this class, or null; throws when Mindbody cannot be read.</summary>
    private async Task<long?> FindLiveVisit(string clientId, int classId, long? visitId, DateTime classStartLocal, CancellationToken ct)
    {
        var site = await _gateway.GetSiteTimeZone(ct);
        var day = StudioGateway.DayParam(DateOnly.FromDateTime(classStartLocal), site);
        var (visits, truncated) = await _gateway.Walk(
            (limit, offset) => _gateway.Read(t => _gateway.Client.ClientApi.GetClientVisits(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.Visits, r => r.PaginationResponse?.TotalResults);
        if (truncated)
            throw StudioException.Unavailable("Could not read the client's visits in full.");
        return visits.FirstOrDefault(v => v.ClassId == classId && (visitId is null || v.Id == visitId) && v.Id is not null
                                          && v.LateCancelled != true
                                          && v.AppointmentStatus != AppointmentStatus.Cancelled
                                          && v.AppointmentStatus != AppointmentStatus.LateCancelled
                                          && v.Action != Action1.Removed)?.Id;
    }

    // ================================================================== one-to-one sessions

    public Task<StudioBookingResponse> BookAppointment(Guid correlationId, string userName, int sessionTypeId, int locationId,
        DateTimeOffset startTime, long? staffId, StudioClientDetails? details, CancellationToken ct) =>
        _gateway.Bounded(async token =>
        {
            var site = await _gateway.GetSiteTimeZone(token);
            var wall = TimeZoneInfo.ConvertTime(startTime, site).DateTime;
            var key = $"{sessionTypeId}:{locationId}:{wall.Ticks}";

            var clientId = await EnsureClient(userName, details, token);
            var done = await FindBooked(userName, StudioBooking.AppointmentKind, key, token);
            if (done is not null)
                return await ToResponse(correlationId, done, token);

            var sessionType = await _gateway.FindAppointmentSessionType(sessionTypeId, token)
                ?? throw StudioException.NotFound($"The studio offers no one-to-one session type {sessionTypeId}.");
            if (sessionType.ResourceRequired == true)
                throw StudioException.Unprocessable("That session type needs a room or resource, which cannot be booked here.");
            var length = sessionType.DefaultTimeLength;
            if (length is null or <= 0)
                throw StudioException.Unprocessable("The studio gives this session type no length.");
            if (!(await _gateway.GetLocations(token)).Any(l => l.Id == locationId))
                throw StudioException.NotFound($"The studio has no location {locationId}.");
            if (new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), site.GetUtcOffset(wall)) <= _gateway.UtcNow)
                throw StudioException.Unprocessable("That time has already passed.");

            // The time must be one this session type can start at.
            var times = await _gateway.Read(t => _gateway.Client.AppointmentApi.GetActiveSessionTimes(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: token), token);
            var starts = times.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
            if (!starts.Any(s => TimeOnly.TryParse(s, out var tod) && tod == TimeOnly.FromDateTime(wall)))
                throw StudioException.Unprocessable("That is not a time this session can start at.");

            var trainer = await ChooseTrainer(sessionTypeId, locationId, wall, staffId, token);
            var end = wall.AddMinutes(length.Value);
            var row = await Book(userName, StudioBooking.AppointmentKind, key, clientId,
                b => { b.StartLocal = wall; b.EndLocal = end; b.StaffId = trainer; },
                () => FindLiveAppointment(clientId, sessionTypeId, wall, null, token),
                async () =>
                {
                    var added = await _gateway.Call(t => _gateway.Client.AppointmentApi.AddAppointment(new()
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = t,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = locationId,
                            SessionTypeId = sessionTypeId,
                            StaffId = trainer,
                            StaffRequested = staffId is not null,
                            StartDateTime = StudioGateway.WallClockForBooking(wall),
                            EndDateTime = StudioGateway.WallClockForBooking(end),
                        },
                    }, cancellationToken: token), token);
                    return added.Appointment?.Id;
                }, token);
            return await ToResponse(correlationId, row, token, sessionTypeId);
        }, ct);

    public Task<StudioCancelResponse> CancelAppointment(Guid correlationId, string userName, long bookingId, CancellationToken ct) =>
        _gateway.Bounded(token => Cancel(correlationId, userName, StudioBooking.AppointmentKind, bookingId,
            async row =>
            {
                await _gateway.Call(t => _gateway.Client.AppointmentApi.UpdateAppointment(new()
                {
                    SiteId = _gateway.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: token), token);
            },
            async row => await FindLiveAppointment(row.MindbodyClientId, null, row.StartLocal!.Value, bookingId, token) is not null,
            token), ct);

    /// <summary>The trainer who will take the session: the one asked for, or the first free one. Must be free then.</summary>
    private async Task<long> ChooseTrainer(int sessionTypeId, int locationId, DateTime wall, long? staffId, CancellationToken ct)
    {
        var day = StudioGateway.DayParam(DateOnly.FromDateTime(wall), await _gateway.GetSiteTimeZone(ct));
        var (items, truncated) = await _gateway.Walk(
            (limit, offset) => _gateway.Read(t => _gateway.Client.AppointmentApi.GetBookableItems(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.Availabilities, r => r.PaginationResponse?.TotalResults);
        if (truncated)
            throw StudioException.Unavailable("Could not confirm which trainers are free.");

        // Availability times are the studio's wall-clock; a session may start from the window's start
        // up to its last bookable start.
        var free = items.Where(a => a.Staff?.Id is not null && a.StartDateTime is not null
                                    && wall >= a.StartDateTime.Value.DateTime
                                    && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime)
            .Select(a => a.Staff!.Id!.Value).Distinct().ToList();
        if (staffId is not null)
            return free.Contains(staffId.Value) ? staffId.Value : throw StudioException.Conflict("That trainer is not free then.");
        return free.Count > 0 ? free[0] : throw StudioException.Conflict("No trainer is free then.");
    }

    private async Task<long?> FindLiveAppointment(string clientId, int? sessionTypeId, DateTime wall, long? appointmentId, CancellationToken ct)
    {
        var day = StudioGateway.DayParam(DateOnly.FromDateTime(wall), await _gateway.GetSiteTimeZone(ct));
        var (appointments, truncated) = await _gateway.Walk(
            (limit, offset) => _gateway.Read(t => _gateway.Client.AppointmentApi.GetStaffAppointments(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.Appointments, r => r.PaginationResponse?.TotalResults);
        if (truncated)
            throw StudioException.Unavailable("Could not read the client's appointments in full.");
        return appointments.FirstOrDefault(a => a.Id is not null
                                                && (appointmentId is null ? a.SessionTypeId == sessionTypeId && a.StartDateTime?.DateTime == wall : a.Id == appointmentId)
                                                && a.Status != Status.Cancelled
                                                && a.Status != Status.LateCancelled)?.Id;
    }

    // ================================================================== the shared booking and cancelling engines

    private async Task<StudioBooking?> FindBooked(string user, string kind, string key, CancellationToken ct) =>
        await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.UserName == user && b.Kind == kind && b.TargetKey == key
                                                                          && b.State == StudioBooking.Booked && b.BookingId != null, ct);

    private static bool IsAmbiguous(SdkException ex) => ex switch
    {
        SdkConnectionException => true,                                         // includes timeouts
        ResponseDeserializationException => true,                               // an answer that could not be read
        ApiException api => (int)api.StatusCode >= 500 || (int)api.StatusCode < 400,
        _ => false,
    };

    private async Task<StudioBooking> Book(string user, string kind, string key, string clientId, Action<StudioBooking> fill,
        Func<Task<long?>> findLive, Func<Task<long?>> create, CancellationToken ct)
    {
        var (row, revive) = await Claim(user, kind, key, clientId, fill, findLive, ct);
        if (row.State == StudioBooking.Booked)
            return row;

        long? id;
        try
        {
            id = await create();
        }
        catch (SdkException ex)
        {
            if (!IsAmbiguous(ex))
            {
                // Refused. A booking that exists anyway (made elsewhere) still means the shopper has their place.
                long? existing = null;
                try { existing = await findLive(); } catch (SdkException) { } catch (StudioException) { }
                if (existing is not null)
                    return await MarkBooked(row, existing.Value, ct);
                await Release(row, revive);
                throw _gateway.Translate(ex);
            }
            return await Settle(row, revive, findLive, ex, ct);
        }
        catch (StudioException)
        {
            await Release(row, revive);
            throw;
        }

        if (id is null)
            return await Settle(row, revive, findLive, null, ct);
        return await MarkBooked(row, id.Value, ct);
    }

    /// <summary>A write that may have landed: look for it. Found = booked; readable and absent = not booked; else unknown.</summary>
    private async Task<StudioBooking> Settle(StudioBooking row, bool revive, Func<Task<long?>> findLive, Exception? cause, CancellationToken ct)
    {
        long? found;
        try
        {
            found = await findLive();
        }
        catch (Exception ex) when (ex is SdkException or StudioException)
        {
            row.State = StudioBooking.Unknown;
            row.Version++;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogWarning("Booking {Kind}/{Key} of {User} left Unknown", row.Kind, row.TargetKey, row.UserName);
            throw StudioException.Unavailable("The studio did not confirm the booking; please repeat the request to find out.", cause ?? ex);
        }
        if (found is not null)
            return await MarkBooked(row, found.Value, ct);
        await Release(row, revive);
        throw StudioException.Unavailable("The studio did not confirm the booking; nothing was booked, please try again.", cause);
    }

    private async Task<StudioBooking> MarkBooked(StudioBooking row, long bookingId, CancellationToken ct)
    {
        row.State = StudioBooking.Booked;
        row.BookingId = bookingId;
        row.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Booked {Kind}/{Key} for {User} as {BookingId}", row.Kind, row.TargetKey, row.UserName, bookingId);
        return row;
    }

    private async Task Release(StudioBooking row, bool revive)
    {
        try
        {
            if (revive)
            {
                row.State = StudioBooking.Cancelled;
                row.Version++;
            }
            else
            {
                _db.StudioBookings.Remove(row);
            }
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release the claim on {Kind}/{Key}; it is settled by the next attempt", row.Kind, row.TargetKey);
        }
    }

    /// <summary>Takes the claim on a booking. Returns a Pending row we own, or the Booked row that already exists.</summary>
    private async Task<(StudioBooking Row, bool Revive)> Claim(string user, string kind, string key, string clientId,
        Action<StudioBooking> fill, Func<Task<long?>> findLive, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == user && b.Kind == kind && b.TargetKey == key, ct);
            if (row is null)
            {
                row = new StudioBooking { UserName = user, Kind = kind, TargetKey = key, MindbodyClientId = clientId, State = StudioBooking.Pending, CreatedUtc = _gateway.UtcNow.UtcDateTime };
                fill(row);
                _db.StudioBookings.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (row, false);
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();      // lost the race: read what the winner wrote
                    continue;
                }
            }

            switch (row.State)
            {
                case StudioBooking.Booked:
                    return (row, false);

                case StudioBooking.Cancelled:
                    row.State = StudioBooking.Pending;
                    row.BookingId = null;
                    row.MindbodyClientId = clientId;
                    row.CreatedUtc = _gateway.UtcNow.UtcDateTime;
                    fill(row);
                    row.Version++;
                    if (await TrySave(ct)) return (row, true);
                    continue;

                case StudioBooking.Cancelling:
                    throw StudioException.Conflict("A cancellation of that booking is in progress.");

                default:    // Pending or Unknown
                    var stale = row.State == StudioBooking.Unknown || _gateway.UtcNow.UtcDateTime - row.CreatedUtc > StaleAfter;
                    if (!stale)
                    {
                        _db.ChangeTracker.Clear();
                        await Task.Delay(WaitStep, ct);     // another attempt is in flight: wait for its result
                        continue;
                    }
                    long? found;
                    try { found = await findLive(); }
                    catch (Exception ex) when (ex is SdkException or StudioException)
                    {
                        throw StudioException.Unavailable("An earlier attempt could not be confirmed; please try again shortly.", ex);
                    }
                    if (found is not null)
                    {
                        row.State = StudioBooking.Booked;
                        row.BookingId = found;
                        row.Version++;
                        if (await TrySave(ct)) return (row, false);
                        continue;
                    }
                    row.State = StudioBooking.Pending;
                    row.CreatedUtc = _gateway.UtcNow.UtcDateTime;
                    row.Version++;
                    if (await TrySave(ct)) return (row, false);
                    continue;
            }
        }
        throw StudioException.Conflict("That booking is being processed; please try again.");
    }

    private async Task<bool> TrySave(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<StudioCancelResponse> Cancel(Guid correlationId, string user, string kind, long bookingId,
        Func<StudioBooking, Task> cancel, Func<StudioBooking, Task<bool>> stillLive, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Another shopper's booking is indistinguishable from one that does not exist.
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == user && b.Kind == kind && b.BookingId == bookingId, ct)
                ?? throw StudioException.NotFound($"You have no booking {bookingId}.");
            if (row.State == StudioBooking.Cancelled)
                return new StudioCancelResponse(correlationId) { BookingId = bookingId };
            if (row.State is not (StudioBooking.Booked or StudioBooking.Cancelling))
                throw StudioException.Conflict("That booking is still being confirmed.");

            row.State = StudioBooking.Cancelling;
            row.Version++;
            if (!await TrySave(ct))
            {
                if (attempt < 3) continue;
                throw StudioException.Conflict("That booking is being changed; please try again.");
            }

            try
            {
                await cancel(row);
            }
            catch (SdkException ex)
            {
                bool? live;
                try { live = await stillLive(row); } catch (Exception e) when (e is SdkException or StudioException) { live = null; }
                if (live == false)
                    return await MarkCancelled(correlationId, row, bookingId);
                if (live == true && !IsAmbiguous(ex))
                {
                    row.State = StudioBooking.Booked;       // refused: the booking stands
                    row.Version++;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    throw _gateway.Translate(ex);
                }
                throw StudioException.Unavailable("The studio did not confirm the cancellation; please repeat the request.", ex);
            }
            return await MarkCancelled(correlationId, row, bookingId);
        }
    }

    private async Task<StudioCancelResponse> MarkCancelled(Guid correlationId, StudioBooking row, long bookingId)
    {
        row.State = StudioBooking.Cancelled;
        row.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
        return new StudioCancelResponse(correlationId) { BookingId = bookingId };
    }

    private async Task<StudioBookingResponse> ToResponse(Guid correlationId, StudioBooking row, CancellationToken ct, int? sessionTypeId = null)
    {
        var site = await _gateway.GetSiteTimeZone(ct);
        return new StudioBookingResponse(correlationId)
        {
            BookingId = row.BookingId!.Value,
            Kind = row.Kind,
            ClassId = row.ClassId,
            SessionTypeId = sessionTypeId ?? (row.Kind == StudioBooking.AppointmentKind ? int.Parse(row.TargetKey.Split(':')[0]) : null),
            TrainerId = row.StaffId,
            StartTime = row.StartLocal is null ? null : StudioGateway.WithSiteOffset(row.StartLocal.Value, site),
            EndTime = row.EndLocal is null ? null : StudioGateway.WithSiteOffset(row.EndLocal.Value, site),
        };
    }
}
