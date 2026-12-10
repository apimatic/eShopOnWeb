using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Bookings and cancellations. Every write is one intent: a repeat of it, a race between two copies,
/// or a call that dropped after the studio acted all end in the same success, settled against the
/// studio's own record of the booking.
/// </summary>
public sealed class StudioBookingService
{
    private sealed record Done;

    private static readonly Done Settled = new();

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioClientDirectory _clients;
    private readonly StudioCatalogService _catalog;
    private readonly Converge _converge;

    public StudioBookingService(MindbodyGateway gateway, SiteClock clock, StudioClientDirectory clients,
        StudioCatalogService catalog, Converge converge)
    {
        _gateway = gateway;
        _clock = clock;
        _clients = clients;
        _catalog = catalog;
        _converge = converge;
    }

    // ---- classes ----------------------------------------------------------------------------------

    /// <summary>A shopper (or, for the front desk, the named shopper) takes a place in a class.</summary>
    public async Task<ClassBookingResponse> BookClassAsync(string userName, int classId, StudioClientDetails? details, bool frontDesk, CancellationToken ct)
    {
        if (classId <= 0)
        {
            throw StudioException.BadRequest("'classId' is required.");
        }

        string clientId;
        if (frontDesk)
        {
            // The front desk places an existing studio client; a new one is created only when details are given.
            clientId = await _clients.FindAsync(userName, ct)
                ?? (HasAnyDetail(details)
                    ? await _clients.EnsureAsync(userName, details, ct)
                    : throw StudioException.NotFound(
                        "That shopper is not a studio client yet. Supply their details (firstName, lastName, homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone, referredBy) to create them."));
        }
        else
        {
            clientId = await _clients.EnsureAsync(userName, details, ct);
        }

        var zone = await _clock.GetAsync(ct);
        Class? loaded = null;
        return await _converge.Once<ClassBookingResponse>($"class:{clientId}:{classId}",
            async c =>
            {
                var (cls, visit) = await LoadAsync(clientId, classId, zone, c);
                loaded = cls;
                return cls is null || visit is null ? null : ClassResponse(cls, visit.Id, zone);
            },
            async c =>
            {
                loaded ??= await _gateway.GetClassByIdAsync(classId, zone, c);
                if (loaded is null)
                {
                    throw StudioException.NotFound($"There is no class {classId}.");
                }
                var refusal = frontDesk ? ClassRules.AdminRefusal(loaded, zone) : ClassRules.ShopperRefusal(loaded, zone);
                if (refusal is { } r)
                {
                    throw new StudioException(r.Status, r.Reason);
                }
                var visit = await _gateway.AddClientToClassAsync(clientId, classId, c);
                return ClassResponse(loaded, visit?.Id, zone);
            }, ct);
    }

    /// <summary>The class and, when the client holds a place in it, that visit.</summary>
    private async Task<(Class? Class, Visit? Visit)> LoadAsync(string clientId, int classId, SiteZone zone, CancellationToken ct)
    {
        var cls = await _gateway.GetClassByIdAsync(classId, zone, ct);
        if (cls is null)
        {
            return (null, null);
        }
        var day = ClassRules.Window(cls, zone) is { } w ? DateOnly.FromDateTime(w.Start.DateTime) : zone.Today;
        var (visits, _) = await _gateway.GetClientVisitsAsync(clientId, day, zone, ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
        return (cls, visit);
    }

    private static bool HasAnyDetail(StudioClientDetails? d) =>
        d is not null && (d.FirstName ?? d.LastName ?? d.AddressLine1 ?? d.City ?? d.State ?? d.PostalCode
                          ?? d.BirthDate ?? d.MobilePhone ?? d.ReferredBy) is not null || d?.HomeLocationId is not null;

    private static ClassBookingResponse ClassResponse(Class c, long? visitId, SiteZone zone)
    {
        var window = ClassRules.Window(c, zone) ?? throw new StudioException(502, "The studio system returned a class without times.");
        return new ClassBookingResponse(c.Id!.Value, c.Id.Value, visitId, c.ClassDescription?.Name, window.Start, window.End);
    }

    /// <summary>A shopper cancels their own place in a class. Cancelling again, or a booking already gone, is still a success.</summary>
    public async Task CancelClassAsync(string userName, int classId, CancellationToken ct)
    {
        var clientId = await _clients.FindAsync(userName, ct)
            ?? throw StudioException.NotFound("You have no studio bookings.");
        var zone = await _clock.GetAsync(ct);

        await _converge.Once<Done>($"cancel-class:{clientId}:{classId}",
            async c =>
            {
                var (cls, visit) = await LoadAsync(clientId, classId, zone, c);
                if (cls is null)
                {
                    throw StudioException.NotFound($"There is no class {classId}.");
                }
                // No place of this client left in the class: it is cancelled.
                return visit is null ? Settled : null;
            },
            async c =>
            {
                var cls = await _gateway.GetClassByIdAsync(classId, zone, c)
                    ?? throw StudioException.NotFound($"There is no class {classId}.");
                if (ClassRules.Window(cls, zone) is { } w && w.Start <= zone.Now)
                {
                    throw StudioException.Conflict("That class has already started, so the booking can no longer be cancelled.");
                }
                // Only ever this caller's own client id: the id comes from their identity, never from the request.
                await _gateway.RemoveClientFromClassAsync(clientId, classId, c);
                return Settled;
            }, ct);
    }

    // ---- one-to-one sessions ------------------------------------------------------------------------

    public async Task<AppointmentBookingResponse> BookAppointmentAsync(string userName, BookStudioAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId <= 0)
        {
            throw StudioException.BadRequest("'sessionTypeId' is required.");
        }
        if (request.StartTime is not { } startTime)
        {
            throw StudioException.BadRequest("'startTime' is required (ISO-8601 date-time with its UTC offset).");
        }
        if (request.LocationId is null or <= 0)
        {
            throw StudioException.BadRequest("'locationId' is required.");
        }
        var locationId = request.LocationId.Value;

        var sessionType = await _catalog.FindAppointmentTypeAsync(request.SessionTypeId, ct);
        var zone = await _clock.GetAsync(ct);
        var wall = zone.ToWall(startTime);
        var length = TimeSpan.FromMinutes(StudioCatalogService.LengthMinutes(sessionType));

        var grid = StudioCatalogService.ParseGrid(await _gateway.GetSessionTimesAsync(request.SessionTypeId, ct));
        // A type with no business-hours grid is bound only by the studio's offered availability, checked below.
        if (wall.Second != 0 || (grid.Count > 0 && !grid.Contains(TimeOnly.FromDateTime(wall))))
        {
            throw StudioException.BadRequest("'startTime' is not a time a session of this type can start. List the times with the slots endpoint.");
        }
        if (zone.At(wall) <= zone.Now)
        {
            throw StudioException.Conflict("That time has already passed.");
        }

        var clientId = await _clients.EnsureAsync(userName, request, ct);
        var day = DateOnly.FromDateTime(wall);

        return await _converge.Once<AppointmentBookingResponse>($"appointment:{clientId}:{request.SessionTypeId}:{wall:yyyyMMddHHmm}",
            async c =>
            {
                var (mine, _) = await _gateway.GetAppointmentsAsync(clientId, null, day, day, zone, c);
                var found = mine.FirstOrDefault(a => a.Id is not null
                    && a.SessionTypeId == request.SessionTypeId
                    && a.StartDateTime is { } s && s.DateTime == wall
                    && !IsCancelled(a));
                return found is null ? null : AppointmentResponse(found, request.SessionTypeId, locationId, wall, length, zone);
            },
            async c =>
            {
                var (offers, truncated) = await _gateway.GetBookableAsync(request.SessionTypeId, day, locationId, zone, c);
                var offer = offers.FirstOrDefault(a =>
                    a.StartDateTime is { } s && a.EndDateTime is { } e
                    && s.DateTime <= wall && wall <= (a.BookableEndDateTime ?? e).DateTime
                    && (request.StaffId is null || a.Staff?.Id == request.StaffId));
                if (offer is null)
                {
                    if (truncated)
                    {
                        throw new StudioException(502, "The studio's availability could not be read in full.");
                    }
                    throw StudioException.Conflict(request.StaffId is null
                        ? "No trainer is free at that time."
                        : "That trainer is not free at that time.");
                }
                var booked = await _gateway.AddAppointmentAsync(clientId, locationId, request.SessionTypeId, offer.Staff?.Id, wall, c)
                    ?? throw new StudioException(502, "The studio system did not return the booking.");
                return AppointmentResponse(booked, request.SessionTypeId, locationId, wall, length, zone);
            }, ct);
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled"));

    private static AppointmentBookingResponse AppointmentResponse(Appointment a, int sessionTypeId, int locationId, DateTime wall, TimeSpan length, SiteZone zone)
    {
        var start = a.StartDateTime is { } s ? zone.FromApi(s) : zone.At(wall);
        var end = a.EndDateTime is { } e ? zone.FromApi(e) : start + length;
        return new AppointmentBookingResponse(a.Id ?? throw new StudioException(502, "The studio system did not return a booking id."),
            sessionTypeId, a.StaffId, a.LocationId ?? locationId, start, end);
    }

    /// <summary>A shopper cancels their own session. Cancelling again is still a success.</summary>
    public async Task CancelAppointmentAsync(string userName, long appointmentId, CancellationToken ct)
    {
        if (appointmentId <= 0 || appointmentId > int.MaxValue)
        {
            throw StudioException.NotFound("There is no such booking.");
        }
        var clientId = await _clients.FindAsync(userName, ct)
            ?? throw StudioException.NotFound("You have no studio bookings.");
        var zone = await _clock.GetAsync(ct);
        var today = zone.Today;
        var ids = new[] { (int)appointmentId };

        async Task<Appointment> Mine(CancellationToken c)
        {
            var (found, _) = await _gateway.GetAppointmentsAsync(null, ids, today.AddYears(-3), today.AddYears(3), zone, c);
            // Someone else's booking looks exactly like no booking.
            return found.FirstOrDefault(a => a.Id == appointmentId && a.ClientId == clientId)
                ?? throw StudioException.NotFound("There is no such booking.");
        }

        await _converge.Once<Done>($"cancel-appointment:{appointmentId}",
            async c => IsCancelled(await Mine(c)) ? Settled : null,
            async c =>
            {
                await Mine(c);
                await _gateway.CancelAppointmentAsync(appointmentId, c);
                return Settled;
            }, ct);
    }
}
