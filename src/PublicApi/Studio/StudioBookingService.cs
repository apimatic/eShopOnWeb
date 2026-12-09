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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Write-side features: creating the studio client once per shopper, booking, and cancelling.
/// Every write follows claim (row in our own store, refused by primary key) → Mindbody call → record result.
/// </summary>
public sealed class StudioBookingService
{
    /// <summary>How long a claim may sit unsettled before another request may take it over.</summary>
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InFlightPoll = TimeSpan.FromMilliseconds(500);
    private const int InFlightPolls = 24;   // ~12 s of waiting on a request that is mid-flight

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _mb;
    private readonly SiteFacts _facts;
    private readonly StudioQueryService _query;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, MindbodyGateway mb, SiteFacts facts, StudioQueryService query,
        UserManager<ApplicationUser> users, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _mb = mb;
        _facts = facts;
        _query = query;
        _users = users;
        _logger = logger;
    }

    // ───────────────────────────── client ─────────────────────────────

    private async Task<StudioClientLink> EnsureClientAsync(string owner, StudioClientDetails details, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.OwnerKey == owner, ct);
        if (link?.State == StudioClientLink.Ready) return link;

        var site = await _facts.GetAsync(ct);
        var user = await _users.FindByNameAsync(owner)
                   ?? throw new StudioException(404, "Your account could not be found.");
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(422, "Your account has no email address, which the studio requires.");
        var profile = ValidateDetails(details, site);

        var inserted = false;
        if (link is null)
        {
            inserted = true;
            link = new StudioClientLink { OwnerKey = owner, HomeLocationId = profile.Location, Email = email };
            _db.StudioClientLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);   // the claim: the primary key refuses a second creator
            }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                _db.ChangeTracker.Clear();
                return await WaitForClientAsync(owner, ct);
            }
        }
        else
        {
            // A claim left unsettled by an earlier request.
            if (DateTime.UtcNow - link.CreatedUtc < StaleClaim)
            {
                _db.ChangeTracker.Clear();
                return await WaitForClientAsync(owner, ct);
            }
        }

        var (first, last) = Names(details, user);
        link.Email = email;
        link.FirstName = first;
        link.LastName = last;
        link.HomeLocationId = profile.Location;

        // Settle first: an earlier attempt may have created the client before its connection failed.
        var adopted = await FindClientAsync(email, first, last, ct);
        if (adopted is not null)
        {
            return await MarkClientReadyAsync(link, adopted.Value, ct);
        }

        if (!inserted)
        {
            link.Touch();   // taking over a stale claim: only one taker wins
            link.CreatedUtc = DateTime.UtcNow;
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                _db.ChangeTracker.Clear();
                throw new StudioException(409, "Your studio profile is being set up; try again in a moment.");
            }
        }

        AddClientResponse response;
        try
        {
            response = await _mb.WriteAsync("AddClient", (token, ro) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = details.AddressLine1!.Trim(),
                    City = details.City!.Trim(),
                    State = details.State!.Trim(),
                    PostalCode = details.PostalCode!.Trim(),
                    BirthDate = StudioTime.ToWire(details.BirthDate!.Value.ToDateTime(TimeOnly.MinValue)),
                    MobilePhone = details.MobilePhone!.Trim(),
                    ReferredBy = profile.Referral,
                    HomeLocation = new Location { Id = profile.Location },
                    SendAccountEmails = false,
                    SendScheduleEmails = false,
                    SendPromotionalEmails = false,
                },
            }, ro, ct), ct);
        }
        catch (StudioException)
        {
            await ReleaseClientClaimAsync(link, ct);   // Mindbody refused: nothing was created
            throw;
        }
        catch (StudioUnknownOutcomeException)
        {
            var found = await TryFindClientAsync(email, first, last, ct);
            if (found is not null) return await MarkClientReadyAsync(link, found.Value, ct);
            throw new StudioException(409, "The studio did not confirm your profile; please try again.");
        }

        if (response.Client?.Id is null)
        {
            await ReleaseClientClaimAsync(link, ct);
            var reason = response.Errors?.Select(e => e.Message).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
            throw new StudioException(422, reason ?? "The studio could not create your profile.");
        }
        return await MarkClientReadyAsync(link, (response.Client.Id, response.Client.UniqueId), ct);
    }

    /// <summary>Another request is creating this shopper's client: wait for it rather than create a second.</summary>
    private async Task<StudioClientLink> WaitForClientAsync(string owner, CancellationToken ct)
    {
        for (var i = 0; i < InFlightPolls; i++)
        {
            var l = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(x => x.OwnerKey == owner, ct);
            if (l?.State == StudioClientLink.Ready) return l;
            await Task.Delay(InFlightPoll, ct);
        }
        throw new StudioException(409, "Your studio profile is being set up; try again in a moment.");
    }

    private async Task<StudioClientLink> MarkClientReadyAsync(StudioClientLink link, (string? Id, long? UniqueId) client, CancellationToken ct)
    {
        link.State = StudioClientLink.Ready;
        link.MindbodyClientId = client.Id;
        link.MindbodyUniqueId = client.UniqueId;
        link.Touch();
        await _db.SaveChangesAsync(ct);
        return link;
    }

    private async Task ReleaseClientClaimAsync(StudioClientLink link, CancellationToken ct)
    {
        try
        {
            _db.StudioClientLinks.Remove(link);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsStoreConflict(ex) || ex is OperationCanceledException)
        {
            _db.ChangeTracker.Clear();   // a stale claim is taken over by the next request
        }
    }

    private async Task<(string? Id, long? UniqueId)?> TryFindClientAsync(string email, string first, string last, CancellationToken ct)
    {
        try { return await FindClientAsync(email, first, last, ct); }
        catch (StudioException) { return null; }
    }

    /// <summary>The one studio client with this email and name, if exactly one exists.</summary>
    private async Task<(string? Id, long? UniqueId)?> FindClientAsync(string email, string first, string last, CancellationToken ct)
    {
        var r = await _mb.ReadAsync("GetClients", (token, ro) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestSearchText = email,
            RequestLimit = 20,
        }, ro, ct), ct);
        var matches = (r.Clients ?? [])
            .Where(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.FirstName, first, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.LastName, last, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(c.Id))
            .ToList();
        return matches.Count == 1 ? (matches[0].Id, matches[0].UniqueId) : null;
    }

    private static (string First, string Last) Names(StudioClientDetails d, ApplicationUser user)
    {
        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(d.FirstName) ? d.FirstName!.Trim() : Cap(parts.FirstOrDefault() ?? "Shopper");
        var last = !string.IsNullOrWhiteSpace(d.LastName) ? d.LastName!.Trim()
            : parts.Length > 1 ? Cap(string.Join(" ", parts.Skip(1))) : "Shopper";
        return (first, last);
    }

    private static (int Location, string Referral) ValidateDetails(StudioClientDetails d, SiteSnapshot site)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
            throw new StudioException(400, $"Your first booking needs these details: {string.Join(", ", missing)}.");

        if (d.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "birthDate must be in the past.");
        if (!site.Locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(422, "homeLocationId is not one of the studio's locations.");
        var referral = site.ReferralTypes.FirstOrDefault(r => string.Equals(r, d.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase))
                       ?? throw new StudioException(422,
                           $"referralSource must be one of: {string.Join(", ", site.ReferralTypes)}.");
        return (d.HomeLocationId!.Value, referral);
    }

    // ───────────────────────────── class booking ─────────────────────────────

    /// <summary>A shopper books a place in a class they can attend.</summary>
    public Task<BookingDto> BookClassAsync(string owner, ClassBookingRequest request, CancellationToken ct) =>
        BookClassCoreAsync(owner, request.ClassId, request, adminBooking: false, ct);

    /// <summary>Front desk places a shopper in any class in the timetable.</summary>
    public async Task<BookingDto> BookClassForShopperAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ShopperUsername))
            throw new StudioException(400, "shopperUsername is required.");
        var owner = request.ShopperUsername.Trim();
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.OwnerKey == owner, ct);
        if (link is null || link.State != StudioClientLink.Ready)
            throw new StudioException(422, "That shopper has not registered with the studio yet; they must make their first booking themselves.");
        return await BookClassCoreAsync(owner, request.ClassId, new StudioClientDetails(), adminBooking: true, ct);
    }

    private async Task<BookingDto> BookClassCoreAsync(string owner, int classId, StudioClientDetails details,
        bool adminBooking, CancellationToken ct)
    {
        if (classId <= 0) throw new StudioException(400, "classId is required.");

        // Already booked (a retry of a request that succeeded): answer success with the same booking.
        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
            b.OwnerKey == owner && b.Kind == StudioBooking.KindClass && b.TargetKey == classId.ToString(), ct);
        if (existing?.State == StudioBooking.Booked)
            return await ToDtoAsync(existing, ct);

        var site = await _facts.GetAsync(ct);

        // The class must be one the timetable offers (shoppers: one they can attend; front desk: any live class).
        var cls = await _query.FindClassAsync(classId, ct)
                  ?? throw new StudioException(404, "That class does not exist.");
        if (adminBooking)
        {
            if (cls.IsCanceled == true) throw new StudioException(422, "That class has been cancelled.");
        }
        else if (!StudioRules.IsOfferedToShoppers(cls, site.Time.NowWall(DateTimeOffset.UtcNow)))
        {
            throw new StudioException(422, "That class is not open for booking.");
        }

        var link = await EnsureClientAsync(owner, details, ct);

        var target = classId.ToString();
        var claim = await ClaimAsync(owner, StudioBooking.KindClass, target, link.MindbodyClientId!, ct,
            describe: b =>
            {
                b.ClassId = classId;
                b.StaffId = cls.Staff?.Id;
                b.LocationId = cls.Location?.Id;
                b.StartLocal = StudioTime.Wall(cls.StartDateTime!.Value);
            },
            reconcile: async b => (await FindVisitAsync(b.MindbodyClientId, classId, cls.StartDateTime!.Value, ct))?.Id is long id
                ? (true, id) : (false, null));
        if (claim.AlreadyBooked) return await ToDtoAsync(claim.Booking, ct);

        var booking = claim.Booking;
        booking.ClassId = classId;
        booking.StaffId = cls.Staff?.Id;
        booking.LocationId = cls.Location?.Id;
        booking.StartLocal = StudioTime.Wall(cls.StartDateTime!.Value);

        long? visitId;
        try
        {
            // Before writing: does the shopper already hold a place (booked elsewhere, or by a request we lost track of)?
            var held = await FindVisitAsync(link.MindbodyClientId!, classId, cls.StartDateTime!.Value, ct);
            if (held is not null)
            {
                booking.State = StudioBooking.Booked;
                booking.MindbodyVisitId = held.Id;
                return await ToDtoAsync(await SaveBookedAsync(booking, ct), ct);
            }

            var r = await _mb.WriteAsync("AddClientToClass", (token, ro) => _mb.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = link.MindbodyClientId!,
                        ClassId = classId,
                        RequirePayment = false,
                        SendEmail = false,
                    },
                }, ro, ct), ct);
            visitId = r.Visit?.Id;
        }
        catch (StudioException)
        {
            // Mindbody refused. If the shopper already holds a place (booked outside this app's records), that is
            // the outcome they asked for; otherwise no booking exists and the claim is released.
            var held = await TryAsync(() => FindVisitAsync(link.MindbodyClientId!, classId, cls.StartDateTime!.Value, ct));
            if (held is null)
            {
                await DropClaimAsync(booking, ct);
                throw;
            }
            visitId = held.Id;
        }
        catch (StudioUnknownOutcomeException)
        {
            var visit = await TryAsync(() => FindVisitAsync(link.MindbodyClientId!, classId, cls.StartDateTime!.Value, ct));
            if (visit is null)
                throw new StudioException(409, "The studio did not confirm the booking; please try again.");
            visitId = visit.Id;
        }

        booking.State = StudioBooking.Booked;
        booking.MindbodyVisitId = visitId;
        return await ToDtoAsync(await SaveBookedAsync(booking, ct), ct);
    }

    // ───────────────────────────── appointment booking ─────────────────────────────

    public async Task<BookingDto> BookAppointmentAsync(string owner, AppointmentBookingRequest request, CancellationToken ct)
    {
        var missing = new List<string>();
        if (request.SessionTypeId <= 0) missing.Add("sessionTypeId");
        if (request.StartTime is null) missing.Add("startTime");
        if (missing.Count > 0)
            throw new StudioException(400, $"Missing required value(s): {string.Join(", ", missing)}.");

        var site = await _facts.GetAsync(ct);
        var wall = site.Time.ToWall(request.StartTime!.Value);
        if (wall <= site.Time.NowWall(DateTimeOffset.UtcNow))
            throw new StudioException(422, "That session time has already passed.");
        var anchored = site.Time.Anchor(wall)
                       ?? throw new StudioException(422, "That session time does not exist.");
        if (anchored.UtcDateTime != request.StartTime.Value.UtcDateTime)
            throw new StudioException(422, "That session time is not valid in the studio's time zone.");

        // The start must be one of the session type's start times (what the slots endpoint lists).
        var (_, type, timesOfDay) = await _query.SessionTimesAsync(request.SessionTypeId, ct);
        if (!timesOfDay.Contains(wall.TimeOfDay))
            throw new StudioException(422, "That is not a start time offered for this session type.");
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        var target = $"{request.SessionTypeId}:{wall:yyyyMMddHHmm}";
        var already = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
            b.OwnerKey == owner && b.Kind == StudioBooking.KindAppointment && b.TargetKey == target, ct);
        if (already?.State == StudioBooking.Booked) return await ToDtoAsync(already, ct);

        // The start and trainer must be a bookable item.
        var items = await BookableAsync(request.SessionTypeId, wall, ct);
        var slot = items.FirstOrDefault(a =>
            (request.StaffId is null || a.Staff?.Id == request.StaffId)
            && a.StartDateTime is not null && a.Location?.Id is not null && a.Staff?.Id is not null
            && StudioTime.Wall(a.StartDateTime.Value) <= wall
            && wall + length <= StudioTime.Wall((a.BookableEndDateTime ?? a.EndDateTime) ?? a.StartDateTime.Value))
            ?? throw new StudioException(422, request.StaffId is null
                ? "No trainer is free at that time."
                : "That trainer is not free at that time.");

        var link = await EnsureClientAsync(owner, request, ct);

        var staffId = slot.Staff!.Id!.Value;
        var locationId = slot.Location!.Id!.Value;

        var claim = await ClaimAsync(owner, StudioBooking.KindAppointment, target, link.MindbodyClientId!, ct,
            describe: b =>
            {
                b.SessionTypeId = request.SessionTypeId;
                b.StaffId = staffId;
                b.LocationId = locationId;
                b.StartLocal = wall;
            },
            reconcile: async b => (await FindAppointmentAsync(b.MindbodyClientId, request.SessionTypeId, wall, ct))?.Id is long id
                ? (true, id) : (false, null));
        if (claim.AlreadyBooked) return await ToDtoAsync(claim.Booking, ct);

        var booking = claim.Booking;
        booking.SessionTypeId = request.SessionTypeId;
        booking.StaffId = staffId;
        booking.LocationId = locationId;
        booking.StartLocal = wall;

        long? appointmentId;
        try
        {
            var held = await FindAppointmentAsync(link.MindbodyClientId!, request.SessionTypeId, wall, ct);
            if (held is not null)
            {
                booking.State = StudioBooking.Booked;
                booking.MindbodyAppointmentId = held.Id;
                return await ToDtoAsync(await SaveBookedAsync(booking, ct), ct);
            }

            var r = await _mb.WriteAsync("AddAppointment", (token, ro) => _mb.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = link.MindbodyClientId!,
                        LocationId = locationId,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = staffId,
                        StartDateTime = StudioTime.ToWire(wall),
                        SendEmail = false,
                        ApplyPayment = false,
                    },
                }, ro, ct), ct);
            appointmentId = r.Appointment?.Id;
        }
        catch (StudioException)
        {
            var held = await TryAsync(() => FindAppointmentAsync(link.MindbodyClientId!, request.SessionTypeId, wall, ct));
            if (held is null)
            {
                await DropClaimAsync(booking, ct);
                throw;
            }
            appointmentId = held.Id;
        }
        catch (StudioUnknownOutcomeException)
        {
            var appt = await TryAsync(() => FindAppointmentAsync(link.MindbodyClientId!, request.SessionTypeId, wall, ct));
            if (appt is null)
                throw new StudioException(409, "The studio did not confirm the booking; please try again.");
            appointmentId = appt.Id;
        }

        booking.State = StudioBooking.Booked;
        booking.MindbodyAppointmentId = appointmentId;
        return await ToDtoAsync(await SaveBookedAsync(booking, ct), ct);
    }

    private async Task<IReadOnlyList<Availability>> BookableAsync(int sessionTypeId, DateTime wall, CancellationToken ct)
    {
        var day = wall.Date;
        return await SiteFacts.Pages<Availability>(async offset =>
        {
            var r = await _mb.ReadAsync("GetBookableItems", (token, ro) => _mb.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = StudioTime.ToWire(day),
                    RequestEndDate = StudioTime.ToWire(day.AddDays(1)),
                    RequestLimit = SiteFacts.PageSize,
                    RequestOffset = offset,
                }, ro, ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
    }

    // ───────────────────────────── cancel ─────────────────────────────

    /// <summary>A shopper cancels their own booking. Unknown or someone else's id: 404. Already cancelled: success.</summary>
    public async Task CancelAsync(string owner, string kind, Guid bookingId, CancellationToken ct)
    {
        var booking = await _db.StudioBookings.FirstOrDefaultAsync(b =>
                          b.BookingId == bookingId && b.OwnerKey == owner && b.Kind == kind, ct)
                      ?? throw new StudioException(404, "Booking not found.");

        if (booking.State == StudioBooking.Cancelled) return;
        if (booking.State == StudioBooking.Claiming)
            throw new StudioException(409, "That booking is still being confirmed; try again in a moment.");
        if (booking.State == StudioBooking.Cancelling)
        {
            if (DateTime.UtcNow - booking.UpdatedUtc < StaleClaim)
                throw new StudioException(409, "That booking is already being cancelled.");
            // A cancel that never settled: re-read before deciding.
            var live = await TryAsync(() => IsStillBookedAsync(booking, ct));
            if (live == false) { await SetStateAsync(booking, StudioBooking.Cancelled, ct); return; }
        }
        else
        {
            booking.State = StudioBooking.Cancelling;   // claim the cancel
        }
        booking.Touch();
        booking.UpdatedUtc = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear();
            throw new StudioException(409, "That booking is being changed by another request; try again.");
        }

        try
        {
            if (booking.Kind == StudioBooking.KindClass)
            {
                await _mb.WriteAsync("RemoveClientFromClass", (token, ro) => _mb.Client.ClassApi.RemoveClientFromClass(
                    new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = booking.ClassId!.Value,
                            ClientId = booking.MindbodyClientId,
                            SendEmail = false,
                        },
                    }, ro, ct), ct);
            }
            else
            {
                await _mb.WriteAsync("UpdateAppointment", (token, ro) => _mb.Client.AppointmentApi.UpdateAppointment(
                    new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest
                        {
                            AppointmentId = booking.MindbodyAppointmentId!.Value,
                            Execute = "cancel",
                            SendEmail = false,
                        },
                    }, ro, ct), ct);
            }
        }
        catch (StudioException ex)
        {
            // Mindbody refused. If it is already gone there, the cancel stands; otherwise the booking is still live.
            var live = await TryAsync(() => IsStillBookedAsync(booking, ct));
            if (live == false) { await SetStateAsync(booking, StudioBooking.Cancelled, ct); return; }
            await SetStateAsync(booking, StudioBooking.Booked, ct);
            throw new StudioException(ex.StatusCode, ex.Message, ex.Code, ex);
        }
        catch (StudioUnknownOutcomeException)
        {
            var live = await TryAsync(() => IsStillBookedAsync(booking, ct));
            if (live == false) { await SetStateAsync(booking, StudioBooking.Cancelled, ct); return; }
            throw new StudioException(409, "The studio did not confirm the cancellation; please try again.");
        }

        await SetStateAsync(booking, StudioBooking.Cancelled, ct);
    }

    /// <summary>True/false from the studio's own records; null when it cannot be told.</summary>
    private async Task<bool?> IsStillBookedAsync(StudioBooking b, CancellationToken ct)
    {
        if (b.StartLocal is null) return null;
        var found = b.Kind == StudioBooking.KindClass
            ? await FindVisitAsync(b.MindbodyClientId, b.ClassId!.Value, StudioTime.ToWire(b.StartLocal.Value), ct) is not null
            : await FindAppointmentAsync(b.MindbodyClientId, b.SessionTypeId!.Value, b.StartLocal.Value, ct) is not null;
        return found;
    }

    // ───────────────────────────── claims & reconciliation ─────────────────────────────

    private async Task<(StudioBooking Booking, bool AlreadyBooked)> ClaimAsync(string owner, string kind, string target,
        string clientId, CancellationToken ct, Action<StudioBooking> describe,
        Func<StudioBooking, Task<(bool Found, long? Id)>> reconcile)
    {
        for (var attempt = 0; attempt < InFlightPolls; attempt++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
                b.OwnerKey == owner && b.Kind == kind && b.TargetKey == target, ct);

            if (row is null)
            {
                row = new StudioBooking { OwnerKey = owner, Kind = kind, TargetKey = target, MindbodyClientId = clientId };
                describe(row);
                _db.StudioBookings.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);   // the claim: the primary key refuses the second caller
                    return (row, false);
                }
                catch (Exception ex) when (IsStoreConflict(ex))
                {
                    _db.ChangeTracker.Clear();
                    continue;   // somebody else claimed it: look at their row
                }
            }

            if (row.State == StudioBooking.Booked) return (row, true);

            if (row.State == StudioBooking.Cancelled)
            {
                // Booking again after a cancel: a fresh booking, taken with a version-guarded update.
                row.State = StudioBooking.Claiming;
                row.BookingId = Guid.NewGuid();
                row.MindbodyClientId = clientId;
                row.MindbodyVisitId = null;
                row.MindbodyAppointmentId = null;
                describe(row);
                row.ClaimedUtc = row.UpdatedUtc = DateTime.UtcNow;
                row.Touch();
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (row, false);
                }
                catch (Exception ex) when (IsStoreConflict(ex))
                {
                    _db.ChangeTracker.Clear();
                    continue;
                }
            }

            if (row.State == StudioBooking.Cancelling)
                throw new StudioException(409, "That booking is being cancelled; try again in a moment.");

            // Claiming: another request (or one that died) holds it. Settle against the studio's records.
            var (found, id) = await TryAsync(() => reconcile(row));
            if (found)
            {
                row.State = StudioBooking.Booked;
                if (kind == StudioBooking.KindClass) row.MindbodyVisitId = id; else row.MindbodyAppointmentId = id;
                try
                {
                    await SaveBookingAsync(row, ct);
                    return (row, true);
                }
                catch (Exception ex) when (IsStoreConflict(ex))
                {
                    _db.ChangeTracker.Clear();   // the request that made the booking recorded it first
                    continue;
                }
            }
            if (DateTime.UtcNow - row.UpdatedUtc < StaleClaim)
            {
                // Another request is mid-flight: let it finish, then answer from its outcome.
                _db.ChangeTracker.Clear();
                await Task.Delay(InFlightPoll, ct);
                continue;
            }
            // Stale and not in the studio's records: take the claim over (only one taker wins).
            row.ClaimedUtc = row.UpdatedUtc = DateTime.UtcNow;
            row.MindbodyClientId = clientId;
            describe(row);
            row.Touch();
            try
            {
                await _db.SaveChangesAsync(ct);
                return (row, false);
            }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                _db.ChangeTracker.Clear();
            }
        }
        throw new StudioException(409, "That booking is being processed by another request; try again in a moment.");
    }

    private async Task DropClaimAsync(StudioBooking booking, CancellationToken ct)
    {
        try
        {
            _db.StudioBookings.Remove(booking);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsStoreConflict(ex) || ex is OperationCanceledException)
        {
            _db.ChangeTracker.Clear();   // a stale claim is reconciled by the next request
        }
    }

    /// <summary>
    /// Records a booking as made. A request waiting on this one may have recorded the same outcome first; the
    /// version check then refuses this save, and the stored (already Booked) row is the answer.
    /// </summary>
    private async Task<StudioBooking> SaveBookedAsync(StudioBooking booking, CancellationToken ct)
    {
        try
        {
            await SaveBookingAsync(booking, ct);
            return booking;
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear();
            var stored = await _db.StudioBookings.FirstOrDefaultAsync(b => b.OwnerKey == booking.OwnerKey
                && b.Kind == booking.Kind && b.TargetKey == booking.TargetKey, ct);
            if (stored is { State: StudioBooking.Booked }) return stored;
            throw new StudioException(409, "That booking is being changed by another request; try again.");
        }
    }

    private async Task SaveBookingAsync(StudioBooking booking, CancellationToken ct)
    {
        booking.UpdatedUtc = DateTime.UtcNow;
        booking.Touch();
        await _db.SaveChangesAsync(ct);
    }

    private async Task SetStateAsync(StudioBooking booking, string state, CancellationToken ct)
    {
        booking.State = state;
        try
        {
            await SaveBookingAsync(booking, ct);
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear();
            var stored = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.OwnerKey == booking.OwnerKey
                && b.Kind == booking.Kind && b.TargetKey == booking.TargetKey, ct);
            if (stored?.State != state)
                throw new StudioException(409, "That booking is being changed by another request; try again.");
        }
    }

    private async Task<Visit?> FindVisitAsync(string clientId, int classId, DateTimeOffset startWire, CancellationToken ct)
    {
        var day = StudioTime.Wall(startWire).Date;
        var r = await _mb.ReadAsync("GetClientVisits", (token, ro) => _mb.Client.ClientApi.GetClientVisits(
            new GetClientVisitsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.ToWire(day),
                RequestEndDate = StudioTime.ToWire(day.AddDays(1)),
                RequestLimit = 100,
            }, ro, ct), ct);
        return r.Visits?.FirstOrDefault(v => v.ClassId == classId && !IsCancelled(v.AppointmentStatus?.Value) && v.LateCancelled != true);
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime wall, CancellationToken ct)
    {
        var day = wall.Date;
        var r = await _mb.ReadAsync("GetStaffAppointments", (token, ro) => _mb.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.ToWire(day),
                RequestEndDate = StudioTime.ToWire(day.AddDays(1)),
                RequestLimit = 100,
            }, ro, ct), ct);
        return r.Appointments?.FirstOrDefault(a => a.SessionTypeId == sessionTypeId
            && a.StartDateTime is not null && StudioTime.Wall(a.StartDateTime.Value) == wall
            && !IsCancelled(a.Status?.Value));
    }

    /// <summary>
    /// What the store raises when it refuses a claim: a primary-key or version conflict. SQL Server surfaces it as
    /// <see cref="DbUpdateException"/>; the in-memory provider (used by the tests) raises ArgumentException (duplicate key) or InvalidOperationException.
    /// </summary>
    private static bool IsStoreConflict(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    private static bool IsCancelled(string? status) => status is "Cancelled" or "LateCancelled";

    private static async Task<T?> TryAsync<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (StudioException) { return default; }
    }

    private async Task<BookingDto> ToDtoAsync(StudioBooking b, CancellationToken ct)
    {
        DateTimeOffset? start = null, end = null;
        if (b.StartLocal is not null)
        {
            var site = await _facts.GetAsync(ct);
            start = site.Time.Anchor(b.StartLocal.Value);
            if (start is not null && b.Kind == StudioBooking.KindAppointment && b.SessionTypeId is int st)
            {
                var minutes = site.SessionTypes.FirstOrDefault(t => t.Id == st)?.DefaultTimeLength ?? 60;
                end = TimeZoneInfo.ConvertTime(start.Value + TimeSpan.FromMinutes(minutes), site.Time.Zone);
            }
            else if (start is not null && b.ClassId is int cid)
            {
                var cls = await _query.FindClassAsync(cid, ct);
                if (cls?.EndDateTime is not null)
                    end = site.Time.Anchor(StudioTime.Wall(cls.EndDateTime.Value));
            }
        }
        return new BookingDto(b.BookingId, b.Kind, b.State, start, end, b.ClassId, b.SessionTypeId, b.StaffId);
    }
}
