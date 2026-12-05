using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio features: what shoppers can see and book, and what the front desk can do.
/// Every Mindbody call goes through <see cref="MindbodyGateway"/>; this class owns the rules and the
/// local records (the studio client per shopper, and the bookings) that keep repeated requests harmless.
/// </summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private const int MaxSlots = 10000;
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(45);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _logger = logger;
    }

    private string SiteId => _mb.SiteId;

    // =============================================================================================
    // 1. Classes
    // =============================================================================================

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var nowWall = MindbodyGateway.WallOf(DateTimeOffset.UtcNow, zone);
        var today = DateOnly.FromDateTime(nowWall);
        var first = from ?? today;
        var last = to ?? (from is null ? today.AddDays(7) : first.AddDays(7));
        if (last < first)
            throw new StudioException(400, "'to' must not be before 'from'.");

        var rangeStart = first.ToDateTime(TimeOnly.MinValue);
        var rangeEnd = last.AddDays(1).ToDateTime(TimeOnly.MinValue);

        var classes = new List<StudioClassDto>();
        int offset = 0, total = 0;
        bool truncated = false;
        for (int page = 0; ; page++)
        {
            if (page >= MaxPages)
            {
                truncated = true;
                break;
            }

            var response = await Run(() => _mb.CallAsync("GetClasses", token => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestStartDateTime = MindbodyGateway.ToStudioWire(rangeStart),
                RequestEndDateTime = MindbodyGateway.ToStudioWire(rangeEnd),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct));

            var items = response.Classes ?? [];
            total = response.PaginationResponse?.TotalResults ?? total;
            foreach (var c in items)
            {
                if (c.Id is not { } id || c.StartDateTime is not { } start || c.EndDateTime is not { } end)
                    continue;
                // Shoppers see classes that are on offer: active, not cancelled, still ahead of them.
                if (c.Active != true || c.IsCanceled == true)
                    continue;
                if (start.DateTime < rangeStart || start.DateTime >= rangeEnd || end.DateTime <= nowWall)
                    continue;
                classes.Add(ToDto(c, id, start, end, zone));
            }

            offset += items.Count;
            if (items.Count == 0 || items.Count < PageSize || offset >= total)
                break;
        }

        classes.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return new StudioClassListResponse(classes, truncated, total);
    }

    private static StudioClassDto ToDto(Class c, int id, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone) =>
        new(id, c.ClassDescription?.Name,
            MindbodyGateway.FromStudioWall(start, zone), MindbodyGateway.FromStudioWall(end, zone),
            c.Location?.Id, c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name, c.MaxCapacity, c.TotalBooked);

    // =============================================================================================
    // 2. Session times
    // =============================================================================================

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null)
            throw new StudioException(400, "sessionTypeId is required.");
        if (from is null || to is null)
            throw new StudioException(400, "'from' and 'to' dates are required.");
        if (to < from)
            throw new StudioException(400, "'to' must not be before 'from'.");

        var zone = await _mb.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(sessionTypeId.Value, ct);
        var grid = await GetGridAsync(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var slots = new List<StudioSlotDto>();
        bool truncated = false;
        for (var day = from.Value; day <= to.Value && !truncated; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                if (slots.Count >= MaxSlots)
                {
                    truncated = true;
                    break;
                }
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                if (zone.IsInvalidTime(wall))
                    continue;
                slots.Add(new StudioSlotDto(MindbodyGateway.AtWall(wall, zone), MindbodyGateway.AtWall(wall.AddMinutes(length), zone)));
            }
        }

        return new StudioSlotListResponse(sessionTypeId.Value, slots, truncated);
    }

    private async Task<SessionType> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await Run(() => _mb.GetSessionTypesAsync(ct));
        return types.FirstOrDefault(t => t.Id == id)
            ?? throw new StudioException(404, $"The studio offers no session type {id}.");
    }

    /// <summary>The times of day a session of this type may start (independent of any trainer's availability).</summary>
    private async Task<IReadOnlyList<TimeSpan>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await Run(() => _mb.CallAsync("GetActiveSessionTimes", token => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct), ct));

        var texts = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? response.ActiveSessionTimes ?? [];
        var grid = new SortedSet<TimeSpan>();
        foreach (var text in texts)
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) && span >= TimeSpan.Zero && span < TimeSpan.FromDays(1))
                grid.Add(span);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, out var dto))
                grid.Add(dto.TimeOfDay);
            else
                throw new StudioException(502, "The studio sent session times in a format that could not be read.");
        }
        return grid.ToList();
    }

    // =============================================================================================
    // 3. Studio client (created once per shopper)
    // =============================================================================================

    private static string[] MissingRegistration(StudioRegistration? r)
    {
        var missing = new List<string>();
        if (r?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(r?.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(r?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(r?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(r?.PostalCode)) missing.Add("postalCode");
        if (r?.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(r?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(r?.ReferralSource)) missing.Add("referralSource");
        return missing.ToArray();
    }

    private async Task<StudioClient> EnsureClientAsync(string user, StudioRegistration? registration, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperName == user, ct);
            if (row is { Status: StudioClientStatus.Active })
                return row;

            if (row is null)
            {
                var claimed = await ClaimClientAsync(user, registration, ct);
                if (claimed is not null)
                    return claimed;
                continue; // somebody else claimed first: look again
            }

            // A claim exists but the client is not active yet: another request is creating it (or died doing so).
            var settled = await SettlePendingClientAsync(row, ct);
            if (settled is not null)
                return settled;
        }
        throw new StudioException(409, "Your studio account is being set up. Please try again in a moment.");
    }

    private async Task<StudioClient?> ClaimClientAsync(string user, StudioRegistration? reg, CancellationToken ct)
    {
        var missing = MissingRegistration(reg);
        if (missing.Length > 0)
            throw new StudioException(400, "Your first booking needs your studio details. Missing: " + string.Join(", ", missing) + ".");
        if (!user.Contains('@') || user.StartsWith('@') || user.EndsWith('@'))
            throw new StudioException(400, "Your account name is not an email address, which the studio needs to create your client.");

        var local = user[..user.IndexOf('@')];
        var row = new StudioClient
        {
            ShopperName = user,
            Status = StudioClientStatus.Pending,
            HomeLocationId = reg!.HomeLocationId!.Value,
            FirstName = Clip(string.IsNullOrWhiteSpace(reg.FirstName) ? local : reg.FirstName.Trim(), 40),
            LastName = Clip(string.IsNullOrWhiteSpace(reg.LastName) ? local : reg.LastName.Trim(), 40),
            Email = user,
        };

        await ValidateRegistrationAsync(reg, ct);

        // Claim first: the primary key refuses a second claimant before anything reaches the studio.
        _db.StudioClients.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(row).State = EntityState.Detached;
            return null;
        }

        try
        {
            var id = await CreateStudioClientAsync(row, reg, ct);
            return await ActivateClientAsync(row, id, ct);
        }
        catch (Exception ex) when (ex is SdkException or StudioException)
        {
            // The outcome may be unknown: look the client up by what we sent before giving up.
            string? found = null;
            try
            {
                found = await FindDuplicateAsync(row, ct);
            }
            catch (Exception lookup) when (lookup is SdkException or StudioException)
            {
                _logger.LogWarning(lookup, "Could not confirm whether the studio client for {User} exists", user);
                if (!MindbodyGateway.IsRefusal(ex) && ex is not StudioException)
                    throw _mb.Translate(ex); // keep the claim: unknown outcome, settled by the next request
            }

            if (found is not null)
                return await ActivateClientAsync(row, found, ct);

            await ReleaseClientClaimAsync(row, ct);
            throw ex is StudioException se ? se : _mb.Translate(ex);
        }
    }

    private async Task<StudioClient> ActivateClientAsync(StudioClient row, string mindbodyId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        row.Status = StudioClientStatus.Active;
        row.MindbodyClientId = mindbodyId;
        _db.StudioClients.Update(row);
        await _db.SaveChangesAsync(ct);
        _db.Entry(row).State = EntityState.Detached;
        return row;
    }

    private async Task ReleaseClientClaimAsync(StudioClient row, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var tracked = await _db.StudioClients.FirstOrDefaultAsync(c => c.ShopperName == row.ShopperName && c.Status == StudioClientStatus.Pending, CancellationToken.None);
        if (tracked is not null)
        {
            _db.StudioClients.Remove(tracked);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        _db.ChangeTracker.Clear();
    }

    private async Task<StudioClient?> SettlePendingClientAsync(StudioClient row, CancellationToken ct)
    {
        var until = DateTime.UtcNow + PendingWait;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(300, ct);
            _db.ChangeTracker.Clear();
            var current = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperName == row.ShopperName, ct);
            if (current is null)
                return null; // released: go round again
            if (current.Status == StudioClientStatus.Active)
                return current;
        }

        // Still pending: ask the studio whether the client was created.
        var found = await Run(() => FindDuplicateAsync(row, ct));
        if (found is not null)
            return await ActivateClientAsync(row, found, ct);

        if (DateTime.UtcNow - row.CreatedUtc > StaleClaim)
        {
            await ReleaseClientClaimAsync(row, ct);
            return null;
        }
        throw new StudioException(409, "Your studio account is being set up. Please try again in a moment.");
    }

    private async Task<string?> FindDuplicateAsync(StudioClient row, CancellationToken ct)
    {
        var response = await _mb.CallAsync("GetClientDuplicates", token => _mb.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestFirstName = row.FirstName,
            RequestLastName = row.LastName,
            RequestEmail = row.Email,
        }, cancellationToken: ct), ct);
        return response.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id))?.Id;
    }

    private async Task ValidateRegistrationAsync(StudioRegistration reg, CancellationToken ct)
    {
        // The studio's required fields: every one must be something this app collects.
        var required = await Run(() => _mb.CallAsync("GetRequiredClientFields", token => _mb.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = token }, cancellationToken: ct), ct));
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy",
        };
        var unknown = (required.RequiredClientFields ?? []).Where(f => !known.Contains(f)).ToList();
        if (unknown.Count > 0)
            throw new StudioException(422, "The studio requires details this app does not collect: " + string.Join(", ", unknown) + ".");

        var locations = await Run(() => _mb.CallAsync("GetLocations", token => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestLimit = PageSize,
        }, cancellationToken: ct), ct));
        if (!(locations.Locations ?? []).Any(l => l.Id == reg.HomeLocationId))
            throw new StudioException(422, $"The studio has no location {reg.HomeLocationId}.");

        var referrals = await Run(() => _mb.CallAsync("GetClientReferralTypes", token => _mb.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = token }, cancellationToken: ct), ct));
        var match = (referrals.ReferralTypes ?? []).FirstOrDefault(r => string.Equals(r, reg.ReferralSource?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new StudioException(422, "referralSource must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        reg.ReferralSource = match;
    }

    private async Task<string> CreateStudioClientAsync(StudioClient row, StudioRegistration reg, CancellationToken ct)
    {
        var response = await _mb.CallAsync("AddClient", token => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            Body = new AddClientRequest
            {
                FirstName = row.FirstName,
                LastName = row.LastName,
                Email = row.Email,
                AddressLine1 = reg.StreetAddress!.Trim(),
                City = reg.City!.Trim(),
                State = reg.State!.Trim(),
                PostalCode = reg.PostalCode!.Trim(),
                BirthDate = MindbodyGateway.ToStudioWire(reg.DateOfBirth!.Value.Date),
                MobilePhone = reg.MobilePhone!.Trim(),
                ReferredBy = reg.ReferralSource,
                HomeLocation = new Location { Id = reg.HomeLocationId },
                SendAccountEmails = false,
                SendScheduleEmails = false,
                SendPromotionalEmails = false,
            },
        }, cancellationToken: ct), ct);

        // A client that already exists comes back as a partial success; the id is still the right one.
        if (string.IsNullOrEmpty(response.Client?.Id))
            throw new StudioException(502, "The studio did not return the new client.");
        return response.Client.Id;
    }

    // =============================================================================================
    // 3/6. Book a class
    // =============================================================================================

    public async Task<StudioBookingResponse> BookClassAsync(string user, BookClassRequest request, CancellationToken ct)
    {
        if (request.ClassId is null)
            throw new StudioException(400, "classId is required.");
        var client = await EnsureClientAsync(user, request, ct);
        return await BookClassForAsync(user, client, request.ClassId.Value, shopperRoute: true, ct);
    }

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw new StudioException(400, "shopper is required.");
        if (request.ClassId is null)
            throw new StudioException(400, "classId is required.");
        var user = request.Shopper.Trim();

        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperName == user, ct);
        if (existing is null && MissingRegistration(request).Length > 0)
            throw new StudioException(404, $"'{user}' is not a studio client yet; they are created with their first booking.");

        var client = await EnsureClientAsync(user, request, ct);
        return await BookClassForAsync(user, client, request.ClassId.Value, shopperRoute: false, ct);
    }

    private async Task<StudioBookingResponse> BookClassForAsync(string user, StudioClient client, int classId, bool shopperRoute, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var key = $"class|{user}|{classId}";

        for (int attempt = 0; attempt < 4; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (row is { Status: StudioBookingStatus.Booked })
                return ToResponse(row, zone); // the same request again: the same success

            var cls = await GetClassAsync(client, classId, ct);
            if (cls.IsCanceled == true)
                throw new StudioException(409, "That class has been cancelled.");
            if (shopperRoute && cls.Active != true)
                throw new StudioException(404, "That class is not on offer.");
            var start = cls.StartDateTime!.Value;
            var end = cls.EndDateTime ?? start.AddHours(1);
            var nowWall = MindbodyGateway.WallOf(DateTimeOffset.UtcNow, zone);
            if (end.DateTime <= nowWall)
                throw new StudioException(409, "That class has already finished.");

            var booking = new StudioBooking
            {
                BookingKey = key,
                ShopperName = user,
                Kind = StudioBookingKind.Class,
                Status = StudioBookingStatus.Pending,
                ClassId = classId,
                StartUtc = MindbodyGateway.FromStudioWall(start, zone).UtcDateTime,
                EndUtc = MindbodyGateway.FromStudioWall(end, zone).UtcDateTime,
            };

            var claimed = await ClaimBookingAsync(booking, row, ct);
            if (!claimed)
            {
                var settled = await SettlePendingBookingAsync(key, client, zone, ct);
                if (settled is not null)
                    return settled;
                continue;
            }

            // Only now does the capacity matter: a repeated request was answered above.
            if (cls.MaxCapacity is { } max && cls.TotalBooked is { } booked && booked >= max)
            {
                await ReleaseBookingAsync(key, ct);
                throw new StudioException(409, "That class is full.");
            }

            try
            {
                var response = await _mb.CallAsync("AddClientToClass", token => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = client.MindbodyClientId!, ClassId = classId },
                }, cancellationToken: ct), ct);

                if (response.Visit?.Id is not { } visitId)
                    throw new StudioException(502, "The studio did not confirm the booking.");
                return await MarkBookedAsync(key, visitId, zone, ct);
            }
            catch (Exception ex) when (ex is SdkException or StudioException)
            {
                // Did the booking land anyway (a lost answer, or "already booked")?
                var visit = await TryFindClassVisitAsync(client, classId, start, ct);
                if (visit?.Id is { } found)
                    return await MarkBookedAsync(key, found, zone, ct);

                // Not in the schedule: the booking did not happen (or could not be confirmed); free the claim so a repeat can try again.
                await ReleaseBookingAsync(key, ct);
                throw _mb.Translate(ex);
            }
        }
        throw new StudioException(409, "Your booking is being processed. Please try again in a moment.");
    }

    private async Task<Class> GetClassAsync(StudioClient client, int classId, CancellationToken ct)
    {
        var response = await Run(() => _mb.CallAsync("GetClasses", token => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestClientId = client.MindbodyClientId,
        }, cancellationToken: ct), ct));
        var cls = response.Classes?.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null)
            throw new StudioException(404, $"The studio has no class {classId}.");
        return cls;
    }

    // =============================================================================================
    // 3. Book a one-to-one session
    // =============================================================================================

    public async Task<StudioBookingResponse> BookAppointmentAsync(string user, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null)
            throw new StudioException(400, "sessionTypeId is required.");
        if (request.StartTime is null)
            throw new StudioException(400, "startTime is required (an ISO-8601 date-time with its UTC offset).");

        var zone = await _mb.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(request.SessionTypeId.Value, ct);
        var wall = MindbodyGateway.WallOf(request.StartTime.Value, zone);
        if (wall <= MindbodyGateway.WallOf(DateTimeOffset.UtcNow, zone))
            throw new StudioException(409, "That time has already passed.");

        var grid = await GetGridAsync(request.SessionTypeId.Value, ct);
        if (!grid.Contains(wall.TimeOfDay))
            throw new StudioException(422, "A session cannot start at that time.");

        var client = await EnsureClientAsync(user, request, ct);
        int locationId = request.LocationId ?? client.HomeLocationId;
        var start = MindbodyGateway.AtWall(wall, zone);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;
        var key = $"appointment|{user}|{type.Id}|{start.UtcDateTime:yyyyMMddTHHmmss}|{locationId}";

        for (int attempt = 0; attempt < 4; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (row is { Status: StudioBookingStatus.Booked })
                return ToResponse(row, zone);

            var trainer = await FindFreeTrainerAsync(type.Id!.Value, locationId, wall, ct);

            var booking = new StudioBooking
            {
                BookingKey = key,
                ShopperName = user,
                Kind = StudioBookingKind.Appointment,
                Status = StudioBookingStatus.Pending,
                StartUtc = start.UtcDateTime,
                EndUtc = start.UtcDateTime.AddMinutes(length),
            };
            if (!await ClaimBookingAsync(booking, row, ct))
            {
                var settled = await SettlePendingBookingAsync(key, client, zone, ct);
                if (settled is not null)
                    return settled;
                continue;
            }

            try
            {
                var response = await _mb.CallAsync("AddAppointment", token => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = client.MindbodyClientId!,
                        LocationId = locationId,
                        SessionTypeId = type.Id,
                        StartDateTime = MindbodyGateway.ToStudioWire(wall),
                        StaffId = trainer,
                    },
                }, cancellationToken: ct), ct);

                if (response.Appointment?.Id is not { } appointmentId)
                    throw new StudioException(502, "The studio did not confirm the booking.");
                return await MarkBookedAsync(key, appointmentId, zone, ct);
            }
            catch (Exception ex) when (ex is SdkException or StudioException)
            {
                var found = await TryFindAppointmentAsync(client, wall, ct);
                if (found is { } id)
                    return await MarkBookedAsync(key, id, zone, ct);
                await ReleaseBookingAsync(key, ct);
                throw _mb.Translate(ex);
            }
        }
        throw new StudioException(409, "Your booking is being processed. Please try again in a moment.");
    }

    /// <summary>A trainer who is free for this session type at this time (any trainer who offers it there).</summary>
    private async Task<long> FindFreeTrainerAsync(int sessionTypeId, int locationId, DateTime wall, CancellationToken ct)
    {
        var day = wall.Date;
        var response = await Run(() => _mb.CallAsync("GetBookableItems", token => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLocationIds = [locationId],
            RequestStartDate = MindbodyGateway.ToStudioWire(day),
            RequestEndDate = MindbodyGateway.ToStudioWire(day.AddDays(1)),
            RequestLimit = 200,
        }, cancellationToken: ct), ct));

        foreach (var a in response.Availabilities ?? [])
        {
            if (a.Staff?.Id is not { } staffId || a.StartDateTime is not { } s)
                continue;
            var lastStart = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime ?? s.DateTime;
            if (s.DateTime <= wall && wall <= lastStart && (a.Location?.Id is null || a.Location.Id == locationId))
                return staffId;
        }
        throw new StudioException(409, "No trainer is free for that session at that time.");
    }

    // =============================================================================================
    // 4. Cancel
    // =============================================================================================

    public Task<StudioBookingResponse> CancelClassBookingAsync(string user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, bookingId, StudioBookingKind.Class, ct);

    public Task<StudioBookingResponse> CancelAppointmentAsync(string user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, bookingId, StudioBookingKind.Appointment, ct);

    private async Task<StudioBookingResponse> CancelAsync(string user, long bookingId, string kind, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            _db.ChangeTracker.Clear();
            // Only the shopper's own booking is visible to them.
            var row = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.ShopperName == user && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);
            if (row is null)
                throw new StudioException(404, "You have no such booking.");
            if (row.Status == StudioBookingStatus.Cancelled)
                return ToResponse(row, zone); // a repeated cancel is a success
            if (row.Status == StudioBookingStatus.Pending)
                throw new StudioException(409, "That booking is still being made. Please try again in a moment.");

            var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperName == user, ct);
            if (client?.MindbodyClientId is null)
                throw new StudioException(404, "You have no such booking.");

            if (row.Status == StudioBookingStatus.Booked)
            {
                row.Status = StudioBookingStatus.Cancelling;
                row.UpdatedUtc = DateTime.UtcNow;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    continue; // a concurrent cancel moved it first: look again
                }
            }

            try
            {
                if (kind == StudioBookingKind.Class)
                {
                    await _mb.CallAsync("RemoveClientFromClass", token => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = client.MindbodyClientId },
                    }, cancellationToken: ct), ct);
                }
                else
                {
                    await _mb.CallAsync("UpdateAppointment", token => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, cancellationToken: ct), ct);
                }
                return await MarkCancelledAsync(row.BookingKey, zone);
            }
            catch (Exception ex) when (ex is SdkException or StudioException)
            {
                // Is the booking gone anyway (a lost answer, or already cancelled in the studio)?
                var stillThere = await IsStillBookedAsync(client, row, zone, ct);
                if (stillThere == false)
                    return await MarkCancelledAsync(row.BookingKey, zone);
                if (stillThere == true && (MindbodyGateway.IsRefusal(ex) || ex is StudioException { StatusCode: < 500 }))
                    await SetStatusAsync(row.BookingKey, StudioBookingStatus.Cancelling, StudioBookingStatus.Booked);
                throw _mb.Translate(ex);
            }
        }
        throw new StudioException(409, "That booking is being changed. Please try again in a moment.");
    }

    private async Task<bool?> IsStillBookedAsync(StudioClient client, StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var wall = MindbodyGateway.WallOf(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone);
            var visits = await ReadScheduleAsync(client, wall.Date, ct);
            return visits.Any(v => v.Id == row.MindbodyBookingId && v.LateCancelled != true
                                   && (row.Kind == StudioBookingKind.Class || v.AppointmentId != null));
        }
        catch (Exception ex) when (ex is SdkException or StudioException)
        {
            _logger.LogWarning(ex, "Could not read the schedule to settle a cancellation");
            return null;
        }
    }

    // =============================================================================================
    // 5. Trainers
    // =============================================================================================

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var trainers = new List<StudioTrainerDto>();
        int offset = 0, total = 0;
        bool truncated = false;
        for (int page = 0; ; page++)
        {
            if (page >= MaxPages)
            {
                truncated = true;
                break;
            }
            var response = await Run(() => _mb.CallAsync("GetStaff", token => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct));

            var items = response.StaffMembers ?? [];
            total = response.PaginationResponse?.TotalResults ?? total;
            foreach (var s in items.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true))
            {
                trainers.Add(new StudioTrainerDto(s.Id,
                    s.DisplayName ?? s.Name ?? string.Join(' ', new[] { s.FirstName, s.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))),
                    s.FirstName, s.LastName, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                    s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active, s.ClassTeacher, s.AppointmentInstructor));
            }
            offset += items.Count;
            if (items.Count == 0 || items.Count < PageSize || offset >= total)
                break;
        }
        return new StudioTrainerListResponse(trainers, truncated, total);
    }

    // =============================================================================================
    // Local booking records
    // =============================================================================================

    /// <summary>Takes the claim on a booking. False when someone else holds it (the caller then settles).</summary>
    private async Task<bool> ClaimBookingAsync(StudioBooking booking, StudioBooking? existing, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        if (existing is { Status: StudioBookingStatus.Cancelled })
        {
            // Booking again after a cancel: the old record is deleted only if it is still the cancelled one.
            _db.Entry(existing).State = EntityState.Deleted;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                return false;
            }
            _db.ChangeTracker.Clear();
        }
        else if (existing is not null)
        {
            return false;
        }

        _db.StudioBookings.Add(booking);
        try
        {
            await _db.SaveChangesAsync(ct);
            _db.Entry(booking).State = EntityState.Detached;
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(booking).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ReleaseBookingAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key && b.Status == StudioBookingStatus.Pending, CancellationToken.None);
        if (row is not null)
        {
            _db.StudioBookings.Remove(row);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateConcurrencyException)
            {
            }
        }
        _db.ChangeTracker.Clear();
    }

    private async Task<StudioBookingResponse> MarkBookedAsync(string key, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstAsync(b => b.BookingKey == key, CancellationToken.None);
        row.Status = StudioBookingStatus.Booked;
        row.MindbodyBookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.Entry(row).State = EntityState.Detached;
        return ToResponse(row, zone);
    }

    private async Task<StudioBookingResponse> MarkCancelledAsync(string key, TimeZoneInfo zone)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstAsync(b => b.BookingKey == key, CancellationToken.None);
        row.Status = StudioBookingStatus.Cancelled;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.Entry(row).State = EntityState.Detached;
        return ToResponse(row, zone);
    }

    private async Task SetStatusAsync(string key, string from, string to)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key && b.Status == from, CancellationToken.None);
        if (row is not null)
        {
            row.Status = to;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        _db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Another request holds the claim. Wait for it; if it never finishes, look in the studio's schedule.
    /// Returns the booking when it turns out to exist, or null to go round again (the claim was released).
    /// </summary>
    private async Task<StudioBookingResponse?> SettlePendingBookingAsync(string key, StudioClient client, TimeZoneInfo zone, CancellationToken ct)
    {
        var until = DateTime.UtcNow + PendingWait;
        while (DateTime.UtcNow < until)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
            if (row is null || row.Status == StudioBookingStatus.Cancelled)
                return null;
            if (row.Status == StudioBookingStatus.Booked)
                return ToResponse(row, zone);
            await Task.Delay(300, ct);
        }

        _db.ChangeTracker.Clear();
        var stuck = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key, ct);
        if (stuck is null)
            return null;
        if (stuck.Status == StudioBookingStatus.Booked)
            return ToResponse(stuck, zone);

        // Still pending: did the booking reach the studio?
        var wall = MindbodyGateway.WallOf(new DateTimeOffset(DateTime.SpecifyKind(stuck.StartUtc, DateTimeKind.Utc)), zone);
        long? found = stuck.Kind == StudioBookingKind.Class
            ? (await TryFindClassVisitAsync(client, stuck.ClassId!.Value, new DateTimeOffset(wall, TimeSpan.Zero), ct))?.Id
            : await TryFindAppointmentAsync(client, wall, ct);
        if (found is { } id)
            return await MarkBookedAsync(key, id, zone, ct);

        if (DateTime.UtcNow - stuck.UpdatedUtc > StaleClaim)
        {
            await ReleaseBookingAsync(key, ct);
            return null;
        }
        throw new StudioException(409, "Your booking is being processed. Please try again in a moment.");
    }

    private static StudioBookingResponse ToResponse(StudioBooking row, TimeZoneInfo zone) =>
        new(row.MindbodyBookingId ?? 0, row.Kind, row.Status == StudioBookingStatus.Cancelled ? "cancelled" : "booked",
            TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone),
            TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc, DateTimeKind.Utc)), zone));

    // =============================================================================================
    // Reading the client's schedule (used to settle unknown outcomes)
    // =============================================================================================

    private async Task<IReadOnlyList<VisitWithWaitlistInfo>> ReadScheduleAsync(StudioClient client, DateTime day, CancellationToken ct)
    {
        var all = new List<VisitWithWaitlistInfo>();
        for (int page = 0; page < 3; page++)
        {
            var response = await _mb.CallAsync("GetClientSchedule", token => _mb.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestClientId = client.MindbodyClientId,
                RequestStartDate = MindbodyGateway.ToStudioWire(day.Date),
                RequestEndDate = MindbodyGateway.ToStudioWire(day.Date.AddDays(1)),
                RequestLimit = PageSize,
                RequestOffset = all.Count,
            }, cancellationToken: ct), ct);
            var items = response.Visits ?? [];
            all.AddRange(items);
            if (items.Count < PageSize)
                break;
        }
        return all;
    }

    private async Task<VisitWithWaitlistInfo?> TryFindClassVisitAsync(StudioClient client, int classId, DateTimeOffset start, CancellationToken ct)
    {
        try
        {
            var visits = await ReadScheduleAsync(client, start.DateTime, ct);
            return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
        }
        catch (Exception ex) when (ex is SdkException or StudioException)
        {
            _logger.LogWarning(ex, "Could not read the schedule to settle a class booking");
            return null;
        }
    }

    private async Task<long?> TryFindAppointmentAsync(StudioClient client, DateTime wall, CancellationToken ct)
    {
        try
        {
            var visits = await ReadScheduleAsync(client, wall.Date, ct);
            return visits.FirstOrDefault(v => v.AppointmentId != null && v.LateCancelled != true && v.StartDateTime?.DateTime == wall)?.Id;
        }
        catch (Exception ex) when (ex is SdkException or StudioException)
        {
            _logger.LogWarning(ex, "Could not read the schedule to settle an appointment booking");
            return null;
        }
    }

    // =============================================================================================

    private static string Clip(string value, int length) => value.Length <= length ? value : value[..length];

    /// <summary>Runs a read, turning any SDK failure into the one failure type the endpoints answer with.</summary>
    private async Task<T> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw _mb.Translate(ex);
        }
    }
}
