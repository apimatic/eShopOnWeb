using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The caller as the studio knows them: the eShop user name and email.</summary>
public sealed record StudioIdentity(string UserId, string Email);

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeardOfStudio { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public sealed class BookingResult
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>True when this answer repeats an earlier identical request instead of making a new booking.</summary>
    public bool Replayed { get; set; }
}

/// <summary>
/// Books and cancels. Every write follows claim -> studio call -> record: the claim is a database row whose primary
/// key refuses a second caller before the studio is reached, and an unclear outcome is settled by re-reading the studio.
/// </summary>
public sealed class StudioBookingService
{
    private static readonly TimeSpan InFlightWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _mb;
    private readonly StudioCatalogService _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, MindbodyGateway mb, StudioCatalogService catalog, UserManager<ApplicationUser> users, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _mb = mb;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    public async Task<StudioIdentity> GetIdentityAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName)) throw new StudioException(HttpStatusCode.Unauthorized, "Sign in first.");
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null);
        if (string.IsNullOrWhiteSpace(email))
            throw StudioException.BadRequest("Your account has no email address, which the studio needs.");
        return new StudioIdentity(user?.UserName ?? userName, email);
    }

    // =================================================================================================== class booking

    public async Task<BookingResult> BookClassAsync(StudioIdentity who, int classId, StudioClientDetails details, CancellationToken ct)
    {
        var zone = await _catalog.GetSiteZoneAsync(ct);
        var cls = await FindClassAsync(classId, zone, ct);
        if (!StudioCatalogService.IsAttendable(cls))
            throw StudioException.Conflict("That class can't be booked online (it is cancelled, closed to online booking or already started).");
        if (cls.MaxCapacity is > 0 && cls.TotalBooked >= cls.MaxCapacity)
            throw StudioException.Conflict("That class is full.");

        var client = await EnsureClientAsync(who, details, ct);
        return await BookClassForAsync(who.UserId, client.ClientId!, cls, zone, ct);
    }

    public async Task<BookingResult> BookClassForShopperAsync(string shopper, int classId, CancellationToken ct)
    {
        // the shopper is named by user name or email; a signed-in identity that is not in the user store is still
        // known to the studio side by the name it signed in with
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        var userId = user?.UserName ?? shopper.Trim();

        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, ct);
        if (client is null && user is null)
            throw StudioException.NotFound($"There is no shopper '{shopper}'.");
        if (client is not { State: StudioClientStates.Created, ClientId: not null })
            throw StudioException.Unprocessable("That shopper is not a studio client yet: they have to make their first booking themselves.");

        var zone = await _catalog.GetSiteZoneAsync(ct);
        var cls = await FindClassAsync(classId, zone, ct);
        if (cls.IsCanceled == true || cls.Active == false)
            throw StudioException.Conflict("That class is cancelled.");
        return await BookClassForAsync(userId, client.ClientId, cls, zone, ct);
    }

    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        // The studio finds a class by id only inside a date window, and the window defaults to today.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        var (classes, _) = await _catalog.ReadClassesAsync(today.AddDays(-1), today.AddDays(400), [classId], hideCancelled: false, ct);
        return classes.FirstOrDefault(c => c.Id == classId)
            ?? throw StudioException.NotFound($"There is no class {classId} in the timetable.");
    }

    private Task<BookingResult> BookClassForAsync(string userId, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = StudioCatalogService.ToSiteTime(cls.StartDateTime!.Value, zone);
        return BookAsync(userId, StudioBookingKinds.Class, classId.ToString(CultureInfo.InvariantCulture), clientId, classId, start,
            async (c) =>
            {
                var response = await _mb.WriteAsync("AddClientToClass", (token, k) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, BookAsDropIn = true },
                }, MindbodyGateway.WriteOptions, k), c);

                var visit = response.Visit;
                if (visit?.WaitlistEntryId is not null)
                    throw StudioException.Conflict("That class is full.");
                return visit?.Id ?? throw new StudioException(HttpStatusCode.BadGateway, "The studio confirmed the booking without a booking id.");
            },
            async (c) =>
            {
                var response = await _mb.ReadAsync("GetClassVisits", (token, k) => _mb.Client.ClassApi.GetClassVisits(new GetClassVisitsOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    RequestClassId = classId,
                }, cancellationToken: k), c);
                return response.Class?.Visits?.FirstOrDefault(v => v.ClientId == clientId && IsActive(v))?.Id;
            }, ct);
    }

    private static bool IsActive(Visit v) =>
        v.LateCancelled != true && v.AppointmentStatus?.ToString() is not ("Cancelled" or "LateCancelled");

    // ============================================================================================= appointment booking

    public async Task<BookingResult> BookAppointmentAsync(StudioIdentity who, int sessionTypeId, int locationId, DateTimeOffset startTime, long? staffId, StudioClientDetails details, CancellationToken ct)
    {
        var zone = await _catalog.GetSiteZoneAsync(ct);
        var type = await _catalog.RequireAppointmentTypeAsync(sessionTypeId, ct);
        var minutes = StudioCatalogService.SessionMinutes(type);
        await RequireLocationAsync(locationId, ct);

        var local = TimeZoneInfo.ConvertTime(startTime, zone).DateTime;
        if (local < TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime)
            throw StudioException.BadRequest("That time has already passed.");

        var grid = await _catalog.GetGridAsync(sessionTypeId, ct);
        if (local.Second != 0 || !grid.Contains(local.TimeOfDay))
            throw StudioException.BadRequest("A session of that type can't start at that time.");

        var date = DateOnly.FromDateTime(local);
        var items = await _mb.ReadAsync("GetBookableItems", (token, c) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLocationIds = [locationId],
            RequestStaffIds = staffId is null ? null : [staffId.Value],
            RequestStartDate = StudioCatalogService.DateParam(date, zone),
            RequestEndDate = StudioCatalogService.DateParam(date, zone),
            RequestLimit = 1000,
        }, cancellationToken: c), ct);

        if ((items.PaginationResponse?.TotalResults ?? 0) > (items.Availabilities?.Count ?? 0))
            throw StudioException.Unprocessable("The trainers' availability could not be read in full, so the time could not be checked.");

        var match = items.Availabilities?.FirstOrDefault(a =>
            a.StartDateTime is { } s && SiteWall(s, zone) <= local &&
            local.AddMinutes(minutes) <= SiteWall(a.EndDateTime ?? a.BookableEndDateTime ?? s, zone).AddSeconds(1) &&
            a.Staff?.Id is not null);
        if (match?.Staff?.Id is not { } trainer)
            throw StudioException.Conflict("No trainer is free at that time.");

        var client = await EnsureClientAsync(who, details, ct);
        var clientId = client.ClientId!;
        var startUtc = TimeZoneInfo.ConvertTime(startTime, TimeZoneInfo.Utc);
        var key = string.Create(CultureInfo.InvariantCulture, $"{sessionTypeId}|{locationId}|{startUtc:yyyyMMddTHHmmssZ}");
        var wall = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);

        return await BookAsync(who.UserId, StudioBookingKinds.Appointment, key, clientId, null, StudioCatalogService.ToSiteTime(wall, zone),
            async (c) =>
            {
                var response = await _mb.WriteAsync("AddAppointment", (token, k) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = sessionTypeId,
                        StaffId = trainer,
                        // Unlike the date filters, the studio takes this start as its own wall-clock time and ignores the
                        // offset (checked against the sandbox), so the SDK's UTC form must carry the site-local wall time.
                        StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                    },
                }, MindbodyGateway.WriteOptions, k), c);
                return response.Appointment?.Id ?? throw new StudioException(HttpStatusCode.BadGateway, "The studio confirmed the booking without a booking id.");
            },
            async (c) =>
            {
                var response = await _mb.ReadAsync("GetStaffAppointments", (token, k) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    RequestClientId = clientId,
                    RequestStartDate = StudioCatalogService.DateParam(date, zone),
                    RequestEndDate = StudioCatalogService.DateParam(date, zone),
                    RequestLimit = 1000,
                }, cancellationToken: k), c);
                return response.Appointments?.FirstOrDefault(a =>
                    a.SessionTypeId == sessionTypeId && a.StaffId == trainer && a.StartDateTime is { } s && s.DateTime == wall &&
                    a.Status?.ToString() is not ("Cancelled" or "LateCancelled"))?.Id;
            }, ct);
    }

    /// <summary>
    /// Availability times come back with an offset when the request dates carry one (they always do from the SDK), so
    /// the SDK value is a true instant; show it on the studio's clock.
    /// </summary>
    private static DateTime SiteWall(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    private async Task RequireLocationAsync(int locationId, CancellationToken ct)
    {
        var locations = await ReadLocationsAsync(ct);
        if (!locations.Any(l => l.Id == locationId))
            throw StudioException.NotFound($"The studio has no location {locationId}.");
    }

    private async Task<IReadOnlyList<Location>> ReadLocationsAsync(CancellationToken ct)
    {
        var response = await _mb.ReadAsync("GetLocations", (token, c) => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            RequestLimit = 1000,
        }, cancellationToken: c), ct);
        var list = response.Locations ?? [];
        if ((response.PaginationResponse?.TotalResults ?? 0) > list.Count)
            throw StudioException.Unprocessable("The studio's locations could not be listed in full, so the location could not be checked.");
        return list;
    }

    // ===================================================================================================== claim engine

    private async Task<BookingResult> BookAsync(string userId, string kind, string key, string clientId, int? classId, DateTimeOffset start,
        Func<CancellationToken, Task<long>> doBook, Func<CancellationToken, Task<long?>> findExisting, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserId == userId && b.Kind == kind && b.Key == key, ct);
            var replay = false;

            if (row is null)
            {
                // CLAIM: the primary key refuses a second caller here, before the studio is reached.
                row = new StudioBooking { UserId = userId, Kind = kind, Key = key, ClientId = clientId, ClassId = classId, StartUtc = start.ToUniversalTime(), State = StudioBookingStates.Booking };
                _db.StudioBookings.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // the primary key refused us (EF providers differ in the exception they raise): the other
                    // caller's row must be there now, so act on it; anything else is a real failure
                    _db.Entry(row).State = EntityState.Detached;
                    if (!await _db.StudioBookings.AsNoTracking().AnyAsync(b => b.UserId == userId && b.Kind == kind && b.Key == key, ct)) throw;
                    continue;
                }
            }
            else
            {
                switch (row.State)
                {
                    case StudioBookingStates.Booked:
                        return ToResult(row, replayed: true);

                    case StudioBookingStates.Cancelling:
                        throw StudioException.Conflict("That booking is being cancelled. Try again in a moment.");

                    case StudioBookingStates.Booking when DateTime.UtcNow - row.UpdatedUtc < Fresh:
                        // another request is booking this right now: wait for it
                        var deadline = DateTime.UtcNow + InFlightWait;
                        while (DateTime.UtcNow < deadline && row.State == StudioBookingStates.Booking)
                        {
                            await Task.Delay(300, ct);
                            await _db.Entry(row).ReloadAsync(ct);
                        }
                        continue;

                    case StudioBookingStates.Booking:
                    case StudioBookingStates.Unknown:
                        // the earlier attempt's outcome is unknown: ask the studio before doing anything
                        var existing = await SettleAsync(findExisting, ct);
                        if (existing is not null)
                        {
                            if (!await TryMoveAsync(row, StudioBookingStates.Booked, existing, ct)) continue;
                            return ToResult(row, replayed: true);
                        }
                        if (!await TryMoveAsync(row, StudioBookingStates.Booking, null, ct)) continue;
                        replay = true;
                        break;

                    default: // Cancelled or Failed: book it again
                        if (!await TryMoveAsync(row, StudioBookingStates.Booking, null, ct)) continue;
                        break;
                }
            }

            // STUDIO CALL, then RECORD
            try
            {
                var bookingId = await doBook(ct);
                await Record(row, StudioBookingStates.Booked, bookingId);
                var result = ToResult(row, replayed: replay);
                result.Replayed = false;
                return result;
            }
            catch (StudioOutcomeUnknownException ex)
            {
                long? found = null;
                try { found = await SettleAsync(findExisting, ct); } catch (Exception inner) when (inner is not OperationCanceledException) { _logger.LogWarning(inner, "Could not settle booking outcome"); }
                if (found is not null)
                {
                    await Record(row, StudioBookingStates.Booked, found);
                    return ToResult(row, replayed: false);
                }
                await Record(row, StudioBookingStates.Unknown, null);
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not confirm the booking. Sending the same request again is safe.", ex);
            }
            catch (StudioException)
            {
                await Record(row, StudioBookingStates.Failed, null); // refused: release the claim
                throw;
            }
        }
        throw StudioException.Conflict("The booking is being changed by another request. Try again.");
    }

    /// <summary>Re-reads the studio on its own short budget so a spent request budget cannot hide the answer.</summary>
    private static async Task<long?> SettleAsync(Func<CancellationToken, Task<long?>> find, CancellationToken ct)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await find(cts.Token);
    }

    private async Task Record(StudioBooking row, string state, long? bookingId)
    {
        row.State = state;
        if (bookingId is not null) row.BookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Booking row changed under us while recording {State}", state);
        }
    }

    /// <summary>Guarded change of state: only one of several racing callers wins.</summary>
    private async Task<bool> TryMoveAsync(StudioBooking row, string state, long? bookingId, CancellationToken ct)
    {
        row.State = state;
        if (bookingId is not null) row.BookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(row).ReloadAsync(ct);
            return false;
        }
    }

    private static BookingResult ToResult(StudioBooking row, bool replayed) => new()
    {
        BookingId = row.BookingId ?? 0,
        Kind = row.Kind,
        Status = row.State,
        ClassId = row.ClassId,
        StartTime = row.StartUtc,
        Replayed = replayed,
    };

    // ======================================================================================================== cancel

    public async Task<BookingResult> CancelAsync(StudioIdentity who, string kind, long bookingId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            // only the caller's own booking is visible to them
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserId == who.UserId && b.Kind == kind && b.BookingId == bookingId, ct)
                ?? throw StudioException.NotFound($"You have no booking {bookingId}.");

            if (row.State == StudioBookingStates.Cancelled) return ToResult(row, replayed: true);
            if (row.State is StudioBookingStates.Booking or StudioBookingStates.Unknown)
                throw StudioException.Conflict("That booking is not confirmed yet.");

            if (!await TryMoveAsync(row, StudioBookingStates.Cancelling, null, ct)) continue;

            try
            {
                if (kind == StudioBookingKinds.Class) await RemoveFromClassAsync(row, ct);
                else await CancelAppointmentAsync(row, ct);
                await Record(row, StudioBookingStates.Cancelled, null);
                return ToResult(row, replayed: false);
            }
            catch (StudioOutcomeUnknownException ex)
            {
                var gone = false;
                try { gone = !(await StillBookedAsync(row)); } catch (Exception inner) when (inner is not OperationCanceledException) { _logger.LogWarning(inner, "Could not settle cancel outcome"); }
                if (gone)
                {
                    await Record(row, StudioBookingStates.Cancelled, null);
                    return ToResult(row, replayed: false);
                }
                await Record(row, StudioBookingStates.Booked, null);
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not confirm the cancellation. Sending the same request again is safe.", ex);
            }
            catch (StudioException)
            {
                await Record(row, StudioBookingStates.Booked, null); // refused: the booking stands
                throw;
            }
        }
        throw StudioException.Conflict("The booking is being changed by another request. Try again.");
    }

    private async Task RemoveFromClassAsync(StudioBooking row, CancellationToken ct)
    {
        var visitId = row.BookingId is { } v and <= int.MaxValue ? (int)v : (int?)null;
        await _mb.WriteAsync("RemoveClientFromClass", (token, k) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.ClientId, VisitId = visitId },
        }, MindbodyGateway.WriteOptions, k), ct);
    }

    private async Task CancelAppointmentAsync(StudioBooking row, CancellationToken ct)
    {
        await _mb.WriteAsync("UpdateAppointment", (token, k) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            Body = new UpdateAppointmentRequest { AppointmentId = row.BookingId!.Value, Execute = "cancel" },
        }, MindbodyGateway.WriteOptions, k), ct);
    }

    private async Task<bool> StillBookedAsync(StudioBooking row)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (row.Kind == StudioBookingKinds.Class)
        {
            var response = await _mb.ReadAsync("GetClassVisits", (token, k) => _mb.Client.ClassApi.GetClassVisits(new GetClassVisitsOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestClassId = row.ClassId!.Value,
            }, cancellationToken: k), cts.Token);
            return response.Class?.Visits?.Any(v => v.Id == row.BookingId && IsActive(v)) == true;
        }
        var apps = await _mb.ReadAsync("GetStaffAppointments", (token, k) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            RequestAppointmentIds = [checked((int)row.BookingId!.Value)],
        }, cancellationToken: k), cts.Token);
        var found = apps.Appointments?.FirstOrDefault(a => a.Id == row.BookingId);
        return found is not null && found.Status?.ToString() is not ("Cancelled" or "LateCancelled");
    }

    // ================================================================================================= studio client

    /// <summary>The shopper's studio client, created once from their eShop identity.</summary>
    public async Task<StudioClient> EnsureClientAsync(StudioIdentity who, StudioClientDetails details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == who.UserId, ct);
            if (row is { State: StudioClientStates.Created, ClientId: not null }) return row;

            if (row is null)
            {
                await ValidateDetailsAsync(details, ct); // nothing is claimed or sent before the details are good
                row = new StudioClient { UserId = who.UserId, HomeLocationId = details.HomeLocationId!.Value, State = StudioClientStates.Creating };
                _db.StudioClients.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _db.Entry(row).State = EntityState.Detached;
                    if (!await _db.StudioClients.AsNoTracking().AnyAsync(c => c.UserId == who.UserId, ct)) throw;
                    continue;
                }
            }
            else if (DateTime.UtcNow - row.CreatedUtc < Fresh)
            {
                var deadline = DateTime.UtcNow + InFlightWait;
                while (DateTime.UtcNow < deadline && row.State == StudioClientStates.Creating)
                {
                    await Task.Delay(300, ct);
                    await _db.Entry(row).ReloadAsync(ct);
                }
                if (row.State == StudioClientStates.Created) return row;
                continue;
            }
            else
            {
                // an earlier attempt never finished: take it over (one caller wins) and find out what happened
                await ValidateDetailsAsync(details, ct);
                row.CreatedUtc = DateTime.UtcNow;
                row.Version = Guid.NewGuid();
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { await _db.Entry(row).ReloadAsync(ct); continue; }
            }

            try
            {
                row.ClientId = await CreateOrFindClientAsync(who, details, ct);
                row.State = StudioClientStates.Created;
                row.Version = Guid.NewGuid();
                await _db.SaveChangesAsync(CancellationToken.None);
                return row;
            }
            catch (StudioOutcomeUnknownException ex)
            {
                _logger.LogWarning(ex, "Studio client creation outcome unknown for a shopper");
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not confirm your registration. Sending the same request again is safe.", ex);
            }
            catch (StudioException)
            {
                // refused: release the claim so the shopper can fix the details and try again
                try { _db.StudioClients.Remove(row); await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
                throw;
            }
        }
        throw StudioException.Conflict("Your studio registration is being processed. Try again.");
    }

    private async Task<string> CreateOrFindClientAsync(StudioIdentity who, StudioClientDetails d, CancellationToken ct)
    {
        var (first, last) = Names(who, d);

        async Task<string?> FindAsync(CancellationToken c)
        {
            var found = await _mb.ReadAsync("GetClientDuplicates", (token, k) => _mb.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestFirstName = first,
                RequestLastName = last,
                RequestEmail = who.Email,
                RequestLimit = 100,
            }, cancellationToken: k), c);
            return found.ClientDuplicates?.FirstOrDefault(x =>
                string.Equals(x.Email, who.Email, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.FirstName, first, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.LastName, last, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await FindAsync(ct);
        if (existing is not null) return existing;

        try
        {
            var response = await _mb.WriteAsync("AddClient", (token, k) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = who.Email,
                    AddressLine1 = d.AddressLine1!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    // noon UTC: the same calendar date whether the studio keeps the offset or not
                    BirthDate = new DateTimeOffset(d.BirthDate!.Value.Year, d.BirthDate.Value.Month, d.BirthDate.Value.Day, 12, 0, 0, TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = d.HowHeardOfStudio!.Trim(),
                    HomeLocation = new Location { Id = d.HomeLocationId },
                },
            }, MindbodyGateway.WriteOptions, k), ct);

            // PartialSuccess still means the client exists
            return response.Client?.Id ?? throw new StudioException(HttpStatusCode.BadGateway, "The studio confirmed the registration without a client id.");
        }
        catch (StudioOutcomeUnknownException)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var found = await FindAsync(cts.Token);
            if (found is not null) return found;
            throw;
        }
    }

    private static (string First, string Last) Names(StudioIdentity who, StudioClientDetails d)
    {
        var local = who.Email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "eShop" : d.LastName.Trim();
        return (first, last);
    }

    private async Task ValidateDetailsAsync(StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.HowHeardOfStudio)) missing.Add("howHeardOfStudio");
        if (missing.Count > 0)
            throw StudioException.BadRequest("Your first booking needs these details: " + string.Join(", ", missing) + ".");

        if (d.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw StudioException.BadRequest("birthDate can't be in the future.");

        var required = await _mb.ReadAsync("GetRequiredClientFields", (token, c) => _mb.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
        }, cancellationToken: c), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "Email", "FirstName", "LastName", "HomeLocation",
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw StudioException.Unprocessable("The studio also requires " + string.Join(", ", unmet) + ", which this app does not collect.");

        var locations = await ReadLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.ReadAsync("GetClientReferralTypes", (token, c) => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
        }, cancellationToken: c), ct);
        var match = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.HowHeardOfStudio!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw StudioException.BadRequest("howHeardOfStudio must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        d.HowHeardOfStudio = match;
    }
}
