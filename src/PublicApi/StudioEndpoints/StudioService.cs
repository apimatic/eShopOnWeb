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
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Mb = MindbodyPublicApi.Models;
using MbReq = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features: classes, session times, bookings, cancellations, trainers.</summary>
public class StudioService
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private const int MaxSlotRangeDays = 1830;

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private TimeZoneInfo? _zone;

    /// <summary>
    /// Query-string date-times are read by the studio as real instants and converted to its own clock, so a
    /// site wall-clock time must be sent with the site's offset. (JSON body fields are the opposite: the
    /// studio reads the clock reading as site-local, so those use <see cref="MindbodyGateway.ToWire"/>.)
    /// </summary>
    private DateTimeOffset Wire(DateTime wall) => MindbodyGateway.FromSiteWall(wall, _zone!);

    public static string IdentityKey(string identity) => identity.Trim().ToLowerInvariant();

    // ------------------------------------------------------------------ classes

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        _zone = await _mb.SiteZoneAsync(ct);
        var today = await _mb.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from.HasValue ? from.Value.AddDays(7) : today.AddDays(7));
        if (end < start)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }

        var zone = await _mb.SiteZoneAsync(ct);
        var classes = await FetchClassesAsync(start, end, null, true, ct);
        var list = classes
            .Where(c => IsAttendable(c, zone))
            .Select(c => ToDto(c, zone))
            .OrderBy(c => c.StartTime)
            .ToList();
        return new StudioClassListResponse(start, end, list);
    }

    private async Task<List<Mb.Class>> FetchClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids,
        bool shopperView, CancellationToken ct)
    {
        var startWire = Wire(from.ToDateTime(TimeOnly.MinValue));
        var endWire = Wire(to.ToDateTime(new TimeOnly(23, 59, 59)));
        return await _mb.WalkAsync<Mb.Class>(async (offset, limit, c) =>
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.ClassApi.GetClasses(
                new MbReq.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestStartDateTime = startWire,
                    RequestEndDateTime = endWire,
                    RequestHideCanceledClasses = shopperView ? true : null,
                    RequestSchedulingWindow = shopperView ? true : null,
                    RequestClassIds = ids,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), "list classes", c);
            return (page.Classes, page.PaginationResponse?.TotalResults);
        }, "list classes", ct);
    }

    private static bool IsAttendable(Mb.Class c, TimeZoneInfo zone)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null)
        {
            return false;
        }

        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false)
        {
            return false;
        }

        return MindbodyGateway.FromSiteWall(c.EndDateTime.Value, zone) > DateTimeOffset.UtcNow;
    }

    private static StudioClassDto ToDto(Mb.Class c, TimeZoneInfo zone) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        MindbodyGateway.FromSiteWall(c.StartDateTime!.Value, zone),
        MindbodyGateway.FromSiteWall(c.EndDateTime!.Value, zone),
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.DisplayName ?? c.Staff?.Name,
        c.MaxCapacity,
        c.TotalBooked);

    /// <summary>Finds a class in the timetable by id, whatever day it is on.</summary>
    private async Task<Mb.Class> FindClassAsync(int classId, CancellationToken ct)
    {
        var today = await _mb.TodayAsync(ct);
        var found = (await FetchClassesAsync(today.AddDays(-365), today.AddDays(730), new[] { classId }, false, ct))
            .FirstOrDefault(c => c.Id == classId);
        return found ?? throw StudioException.NotFound($"There is no class {classId} in the studio timetable.");
    }

    // ------------------------------------------------------------------ session times

    private async Task<List<Mb.SessionType>> SessionTypesAsync(CancellationToken ct)
        => await _mb.WalkAsync<Mb.SessionType>(async (offset, limit, c) =>
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.SiteApi.GetSessionTypes(
                new MbReq.SiteApi.GetSessionTypesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), "list session types", c);
            return (page.SessionTypes, page.PaginationResponse?.TotalResults);
        }, "list session types", ct);

    private async Task<Mb.SessionType> AppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var type = (await SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null)
        {
            throw StudioException.NotFound($"There is no session type {sessionTypeId}.");
        }

        if (type.Type != MindbodyPublicApi.Models.Enums.Type1.Appointment)
        {
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session.");
        }

        return type;
    }

    private async Task<List<TimeSpan>> StartTimesOfDayAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _mb.CallAsync((token, t) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new MbReq.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: t), "read session times", ct);

        var forType = response.SessionTypeActiveSessionTimes?
            .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (forType is null)
        {
            // Without a per-type entry there is nothing that belongs to this type.
            return new List<TimeSpan>();
        }

        var times = new List<TimeSpan>();
        foreach (var s in forType)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts))
            {
                times.Add(ts);
            }
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                times.Add(dto.TimeOfDay);
            }
            else
            {
                throw new StudioException(502, "The studio returned a session time that could not be read.");
            }
        }

        return times.Distinct().OrderBy(t => t).ToList();
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to,
        CancellationToken ct)
    {
        if (to < from)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }

        if (to.DayNumber - from.DayNumber > MaxSlotRangeDays)
        {
            throw StudioException.BadRequest($"The date range may not be longer than {MaxSlotRangeDays} days.");
        }

        var type = await AppointmentTypeAsync(sessionTypeId, ct);
        var times = await StartTimesOfDayAsync(sessionTypeId, ct);
        var zone = await _mb.SiteZoneAsync(ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(TimeOnly.MinValue).Add(t);
                if (zone.IsInvalidTime(wall))
                {
                    continue;
                }

                slots.Add(new StudioSlotDto(
                    MindbodyGateway.FromSiteWall(wall, zone),
                    MindbodyGateway.FromSiteWall(wall.Add(length), zone)));
            }
        }

        return new StudioSlotListResponse(sessionTypeId, from, to, slots);
    }

    // ------------------------------------------------------------------ trainers

    public async Task<List<StudioTrainerDto>> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _mb.WalkAsync<Mb.Staff>(async (offset, limit, c) =>
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.StaffApi.GetStaff(
                new MbReq.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), "list trainers", c);
            return (page.StaffMembers, page.PaginationResponse?.TotalResults);
        }, "list trainers", ct);

        return staff
            .Where(s => s.Id.HasValue && s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new StudioTrainerDto(
                s.Id!.Value, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.ClassTeacher == true, s.AppointmentInstructor == true))
            .ToList();
    }

    // ------------------------------------------------------------------ studio client

    private static string StudioClientId(string identityKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identityKey));
        return "es" + Convert.ToHexString(hash, 0, 7).ToLowerInvariant();
    }

    private static string Reference(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>Returns the studio client id for the identity, creating the client once on the first booking.</summary>
    private async Task<string> EnsureClientAsync(string identity, StudioClientDetails? details, CancellationToken ct)
    {
        var key = IdentityKey(identity);
        while (true)
        {
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityKey == key, ct);
            if (link is { Status: StudioClientLink.Ready })
            {
                return link.MindbodyClientId;
            }

            if (link is null)
            {
                var checkedDetails = await ValidateNewClientAsync(identity, details, ct);
                var fresh = new StudioClientLink
                {
                    IdentityKey = key,
                    MindbodyClientId = StudioClientId(key),
                    HomeLocationId = checkedDetails.HomeLocationId!.Value,
                    Status = StudioClientLink.Pending,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                _db.StudioClientLinks.Add(fresh);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _db.Entry(fresh).State = EntityState.Detached;
                    if (!await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.IdentityKey == key, ct))
                    {
                        throw; // not a duplicate: a real storage failure
                    }

                    continue; // somebody else holds the claim; wait for their result
                }

                return await CreateClientAsync(fresh, identity, checkedDetails, ct);
            }

            // Pending: the first request is creating the client. Wait for it, or take over a stale claim.
            if (DateTimeOffset.UtcNow - link.UpdatedAt > Lease)
            {
                var tracked = await _db.StudioClientLinks.FirstAsync(l => l.IdentityKey == key, ct);
                tracked.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                var checkedDetails = await ValidateNewClientAsync(identity, details, ct);
                return await CreateClientAsync(tracked, identity, checkedDetails, ct);
            }

            await Task.Delay(250, ct);
        }
    }

    private async Task<StudioClientDetails> ValidateNewClientAsync(string identity, StudioClientDetails? d,
        CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(d.LastName)) missing.Add("lastName");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
        {
            throw StudioException.BadRequest(
                "Your first booking must include your details. Missing: " + string.Join(", ", missing) + ".");
        }

        var today = await _mb.TodayAsync(ct);
        if (d.DateOfBirth!.Value >= today)
        {
            throw StudioException.BadRequest("dateOfBirth must be in the past.");
        }

        var locations = await _mb.WalkAsync<Mb.Location>(async (offset, limit, c) =>
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.SiteApi.GetLocations(
                new MbReq.SiteApi.GetLocationsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), "list locations", c);
            return (page.Locations, page.PaginationResponse?.TotalResults);
        }, "list locations", ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
        {
            throw StudioException.BadRequest("homeLocationId must be one of the studio's locations: " +
                string.Join(", ", locations.Where(l => l.Id.HasValue).Select(l => l.Id)) + ".");
        }

        var referrals = await _mb.CallAsync((token, t) => _mb.Client.ClientApi.GetClientReferralTypes(
            new MbReq.ClientApi.GetClientReferralTypesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
            }, cancellationToken: t), "list referral types", ct);
        var match = referrals.ReferralTypes?.FirstOrDefault(r =>
            string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw StudioException.BadRequest("referredBy must be one of: " +
                string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");
        }

        var required = await _mb.CallAsync((token, t) => _mb.Client.ClientApi.GetRequiredClientFields(
            new MbReq.ClientApi.GetRequiredClientFieldsRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
            }, cancellationToken: t), "read required client fields", ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation", "Email",
        };
        var unmet = (required.RequiredClientFields ?? Array.Empty<string>()).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
        {
            throw StudioException.BadRequest("The studio also requires: " + string.Join(", ", unmet) + ".");
        }

        return new StudioClientDetails
        {
            HomeLocationId = d.HomeLocationId,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            StreetAddress = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            DateOfBirth = d.DateOfBirth,
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = match,
        };
    }

    private async Task<string> CreateClientAsync(StudioClientLink link, string identity, StudioClientDetails d,
        CancellationToken ct)
    {
        var id = link.MindbodyClientId;
        string? email = (await _users.FindByNameAsync(identity))?.Email;
        if (string.IsNullOrWhiteSpace(email) && identity.Contains('@'))
        {
            email = identity.Trim();
        }

        try
        {
            if (await ClientExistsAsync(id, ct))
            {
                return await MarkReadyAsync(link);
            }

            await _mb.CallAsync((token, t) => _mb.Client.ClientApi.AddClient(
                new MbReq.ClientApi.AddClientOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new Mb.AddClientRequest
                    {
                        NewId = id,
                        FirstName = d.FirstName!,
                        LastName = d.LastName!,
                        Email = email,
                        AddressLine1 = d.StreetAddress,
                        City = d.City,
                        State = d.State,
                        PostalCode = d.PostalCode,
                        BirthDate = MindbodyGateway.ToWire(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue)),
                        MobilePhone = d.MobilePhone,
                        ReferredBy = d.ReferredBy,
                        HomeLocation = new Mb.Location { Id = d.HomeLocationId },
                    },
                }, cancellationToken: t), "create the studio client", ct);
            return await MarkReadyAsync(link);
        }
        catch (StudioException ex)
        {
            // The studio may hold the client already (earlier attempt, another instance, lost reply).
            if (await TryClientExistsAsync(id, ct))
            {
                _logger.LogWarning("Studio client {ClientId} already existed; carrying on with it", id);
                return await MarkReadyAsync(link);
            }

            if (!ex.Transport)
            {
                _db.StudioClientLinks.Remove(link);
                await _db.SaveChangesAsync(CancellationToken.None);
            }

            throw;
        }
    }

    private async Task<string> MarkReadyAsync(StudioClientLink link)
    {
        link.Status = StudioClientLink.Ready;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return link.MindbodyClientId;
    }

    private async Task<bool> ClientExistsAsync(string id, CancellationToken ct)
    {
        var response = await _mb.CallAsync((token, t) => _mb.Client.ClientApi.GetClients(
            new MbReq.ClientApi.GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientIDs = new[] { id },
            }, cancellationToken: t), "look up the studio client", ct);
        return response.Clients?.Any(c => c.Id == id) == true;
    }

    private async Task<bool> TryClientExistsAsync(string id, CancellationToken ct)
    {
        try
        {
            return await ClientExistsAsync(id, ct);
        }
        catch (StudioException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ claims

    private async Task<StudioClaim> RunClaimedAsync(string key, Func<StudioClaim> create,
        Func<StudioClaim, bool, Task> work, CancellationToken ct)
    {
        var attempts = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var claim = create();
            claim.Key = key;
            claim.Status = StudioClaim.Pending;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            _db.StudioClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is null)
                {
                    // The claim was released between our insert and this read: try again as the first caller.
                    if (++attempts > 20)
                    {
                        throw;
                    }

                    continue;
                }

                if (existing.Status == StudioClaim.Done)
                {
                    return existing;
                }

                if (DateTimeOffset.UtcNow - existing.UpdatedAt > Lease)
                {
                    var tracked = await _db.StudioClaims.FirstAsync(c => c.Key == key, ct);
                    tracked.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return await PerformAsync(tracked, true, work);
                }

                await Task.Delay(250, ct);
                continue;
            }

            return await PerformAsync(claim, false, work);
        }
    }

    private async Task<StudioClaim> PerformAsync(StudioClaim claim, bool takeover, Func<StudioClaim, bool, Task> work)
    {
        try
        {
            await work(claim, takeover);
        }
        catch (StudioException ex) when (!ex.Transport)
        {
            _db.StudioClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        claim.Status = StudioClaim.Done;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return claim;
    }

    private static StudioBookingDto ToBooking(StudioClaim c) => new(
        c.Kind, c.ProviderBookingId ?? 0, c.ClassId, c.SessionTypeId, c.LocationId, c.StaffId, c.StartTime, c.EndTime);

    // ------------------------------------------------------------------ class booking

    public Task<StudioBookingDto> BookClassAsync(string identity, ClassBookingRequest request, CancellationToken ct)
        => BookClassCoreAsync(identity, request.ClassId, request, shopperView: true, ct);

    public async Task<StudioBookingDto> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
        {
            throw StudioException.BadRequest("shopper is required.");
        }

        var key = IdentityKey(request.Shopper);
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityKey == key, ct);
        if (link is not { Status: StudioClientLink.Ready })
        {
            throw StudioException.NotFound(
                $"'{request.Shopper.Trim()}' is not a studio client yet; they must make their first booking themselves.");
        }

        return await BookClassCoreAsync(request.Shopper, request.ClassId, null, shopperView: false, ct);
    }

    private async Task<StudioBookingDto> BookClassCoreAsync(string identity, int classId,
        StudioClientDetails? details, bool shopperView, CancellationToken ct)
    {
        if (classId <= 0)
        {
            throw StudioException.BadRequest("classId is required.");
        }

        var zone = _zone = await _mb.SiteZoneAsync(ct);
        var cls = await FindClassAsync(classId, ct);
        if (cls.IsCanceled == true || cls.Active == false)
        {
            throw StudioException.Conflict("That class is cancelled.");
        }

        if (cls.StartDateTime is null || cls.EndDateTime is null)
        {
            throw new StudioException(502, "The studio returned a class without times.");
        }

        var start = MindbodyGateway.FromSiteWall(cls.StartDateTime.Value, zone);
        var end = MindbodyGateway.FromSiteWall(cls.EndDateTime.Value, zone);
        if (shopperView)
        {
            if (end <= DateTimeOffset.UtcNow)
            {
                throw StudioException.Conflict("That class has already ended.");
            }

            if (cls.IsAvailable == false)
            {
                throw StudioException.Conflict("That class is not open for booking (it may be full).");
            }
        }
        else if (cls.IsAvailable == false)
        {
            throw StudioException.Conflict("That class is full.");
        }

        var clientId = await EnsureClientAsync(identity, details, ct);
        var idKey = IdentityKey(identity);
        var claim = await RunClaimedAsync($"class|{idKey}|{classId}",
            () => new StudioClaim
            {
                Kind = StudioClaim.ClassKind,
                OwnerIdentity = idKey,
                MindbodyClientId = clientId,
                ClassId = classId,
                LocationId = cls.Location?.Id,
                StartTime = start,
                EndTime = end,
            },
            async (c, takeover) =>
            {
                long? visitId = null;
                if (takeover)
                {
                    visitId = await FindClassVisitAsync(clientId, classId, cls.StartDateTime.Value, ct);
                }

                if (visitId is null)
                {
                    try
                    {
                        var added = await _mb.CallAsync((token, t) => _mb.Client.ClassApi.AddClientToClass(
                            new MbReq.ClassApi.AddClientToClassOperationRequest
                            {
                                SiteId = _mb.SiteId,
                                Authorization = token,
                                Body = new Mb.AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                            }, cancellationToken: t), "book the class", ct);
                        if (added.Visit?.WaitlistEntryId is not null || added.Visit?.Id is null)
                        {
                            throw StudioException.Conflict("The class is full; you were not booked.");
                        }

                        visitId = added.Visit.Id;
                    }
                    catch (StudioException ex) when (ex.StatusCode != 409)
                    {
                        // Already booked (earlier attempt, lost reply)? Then the work is done.
                        visitId = await TryFindClassVisitAsync(clientId, classId, cls.StartDateTime.Value, ct);
                        if (visitId is null)
                        {
                            throw;
                        }

                        _logger.LogWarning("Class {ClassId} was already booked for client {ClientId}", classId, clientId);
                    }
                }

                c.ProviderBookingId = visitId;
            }, ct);

        return ToBooking(claim);
    }

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classWall,
        CancellationToken ct)
    {
        var day = classWall.DateTime.Date;
        var visits = await _mb.WalkAsync<Mb.VisitWithWaitlistInfo>(async (offset, limit, c) =>
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.ClientApi.GetClientSchedule(
                new MbReq.ClientApi.GetClientScheduleOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = Wire(day.AddDays(-1)),
                    RequestEndDate = Wire(day.AddDays(2)),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), "read the client's schedule", c);
            return (page.Visits, page.PaginationResponse?.TotalResults);
        }, "read the client's schedule", ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    private async Task<long?> TryFindClassVisitAsync(string clientId, int classId, DateTimeOffset classWall,
        CancellationToken ct)
    {
        try
        {
            return await FindClassVisitAsync(clientId, classId, classWall, ct);
        }
        catch (StudioException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ appointment booking

    public async Task<StudioBookingDto> BookAppointmentAsync(string identity, AppointmentBookingRequest request,
        CancellationToken ct)
    {
        if (request.SessionTypeId <= 0 || request.StartTime == default)
        {
            throw StudioException.BadRequest("sessionTypeId and startTime are required.");
        }

        var type = await AppointmentTypeAsync(request.SessionTypeId, ct);
        var zone = _zone = await _mb.SiteZoneAsync(ct);
        var wall = TimeZoneInfo.ConvertTime(request.StartTime, zone).DateTime;
        wall = new DateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, 0, DateTimeKind.Unspecified);
        var startUtc = MindbodyGateway.FromSiteWall(wall, zone);
        if (startUtc <= DateTimeOffset.UtcNow)
        {
            throw StudioException.BadRequest("startTime must be in the future.");
        }

        var times = await StartTimesOfDayAsync(request.SessionTypeId, ct);
        if (!times.Contains(wall.TimeOfDay))
        {
            throw StudioException.Conflict("That is not a time a session of this type can start. See /api/studio/slots.");
        }

        // A trainer must be free at that time, at a location the studio offers for it.
        var windows = await _mb.WalkAsync<Mb.Availability>(async (offset, limit, c) =>
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.AppointmentApi.GetBookableItems(
                new MbReq.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = new[] { request.SessionTypeId },
                    RequestStartDate = Wire(wall.Date),
                    RequestEndDate = Wire(wall.Date),
                    RequestLocationIds = request.LocationId.HasValue ? new[] { request.LocationId.Value } : null,
                    RequestStaffIds = request.StaffId.HasValue ? new[] { request.StaffId.Value } : null,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), "look for a free trainer", c);
            return (page.Availabilities, page.PaginationResponse?.TotalResults);
        }, "look for a free trainer", ct);

        var chosen = windows
            .Where(a => a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null)
            .Where(a =>
            {
                var s = DateTime.SpecifyKind(a.StartDateTime!.Value.DateTime, DateTimeKind.Unspecified);
                var lastStart = a.BookableEndDateTime ?? a.EndDateTime;
                var e = lastStart.HasValue ? DateTime.SpecifyKind(lastStart.Value.DateTime, DateTimeKind.Unspecified) : s;
                return s <= wall && wall <= e;
            })
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (chosen is null)
        {
            throw StudioException.Conflict("No trainer is free for that session at that time.");
        }

        var staffId = chosen.Staff!.Id!.Value;
        var locationId = chosen.Location!.Id!.Value;
        var clientId = await EnsureClientAsync(identity, request, ct);
        var idKey = IdentityKey(identity);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);
        var claimKey = $"appt|{idKey}|{request.SessionTypeId}|{startUtc.UtcDateTime:yyyyMMddTHHmmZ}";
        var reference = Reference(claimKey);

        var claim = await RunClaimedAsync(claimKey,
            () => new StudioClaim
            {
                Kind = StudioClaim.AppointmentKind,
                OwnerIdentity = idKey,
                MindbodyClientId = clientId,
                SessionTypeId = request.SessionTypeId,
                LocationId = locationId,
                StaffId = staffId,
                StartTime = startUtc,
                EndTime = MindbodyGateway.FromSiteWall(wall.Add(length), zone),
            },
            async (c, takeover) =>
            {
                long? appointmentId = null;
                if (takeover)
                {
                    appointmentId = await FindAppointmentAsync(clientId, wall, reference, request.SessionTypeId, ct);
                }

                if (appointmentId is null)
                {
                    try
                    {
                        var added = await _mb.CallAsync((token, t) => _mb.Client.AppointmentApi.AddAppointment(
                            new MbReq.AppointmentApi.AddAppointmentOperationRequest
                            {
                                SiteId = _mb.SiteId,
                                Authorization = token,
                                Body = new Mb.AddAppointmentRequest
                                {
                                    ClientId = clientId,
                                    LocationId = locationId,
                                    SessionTypeId = request.SessionTypeId,
                                    StaffId = staffId,
                                    StartDateTime = MindbodyGateway.ToWire(wall),
                                    PartnerExternalId = reference,
                                    ApplyPayment = false,
                                },
                            }, cancellationToken: t), "book the session", ct);
                        appointmentId = added.Appointment?.Id
                            ?? throw new StudioException(502, "The studio did not confirm the session.", transport: true);
                    }
                    catch (StudioException ex)
                    {
                        appointmentId = await TryFindAppointmentAsync(clientId, wall, reference, request.SessionTypeId, ct);
                        if (appointmentId is null)
                        {
                            throw;
                        }

                        _logger.LogWarning("Session at {Start} was already booked ({Status})", wall, ex.StatusCode);
                    }
                }

                c.ProviderBookingId = appointmentId;
            }, ct);

        return ToBooking(claim);
    }

    private async Task<long?> FindAppointmentAsync(string clientId, DateTime wall, string reference, int sessionTypeId,
        CancellationToken ct)
    {
        var appointments = await _mb.WalkAsync<Mb.Appointment>(async (offset, limit, c) =>
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.AppointmentApi.GetStaffAppointments(
                new MbReq.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = Wire(wall.Date.AddDays(-1)),
                    RequestEndDate = Wire(wall.Date.AddDays(2)),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), "read the client's sessions", c);
            return (page.Appointments, page.PaginationResponse?.TotalResults);
        }, "read the client's sessions", ct);

        return appointments.FirstOrDefault(a =>
            !IsCancelled(a) &&
            (a.PartnerExternalId == reference ||
             (a.SessionTypeId == sessionTypeId && a.StartDateTime.HasValue && a.StartDateTime.Value.DateTime == wall)))?.Id;
    }

    private async Task<long?> TryFindAppointmentAsync(string clientId, DateTime wall, string reference,
        int sessionTypeId, CancellationToken ct)
    {
        try
        {
            return await FindAppointmentAsync(clientId, wall, reference, sessionTypeId, ct);
        }
        catch (StudioException)
        {
            return null;
        }
    }

    private static bool IsCancelled(Mb.Appointment a)
        => a.Status?.ToString()?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true;

    // ------------------------------------------------------------------ cancel

    public Task<StudioCancelDto> CancelClassBookingAsync(string identity, long bookingId, CancellationToken ct)
        => CancelAsync(identity, StudioClaim.ClassKind, bookingId, ct);

    public Task<StudioCancelDto> CancelAppointmentBookingAsync(string identity, long bookingId, CancellationToken ct)
        => CancelAsync(identity, StudioClaim.AppointmentKind, bookingId, ct);

    private async Task<StudioCancelDto> CancelAsync(string identity, string kind, long bookingId, CancellationToken ct)
    {
        var idKey = IdentityKey(identity);
        var cancelKey = $"cancel|{kind}|{bookingId}";
        const string notFound = "No such booking was made for your account.";

        var done = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == cancelKey, ct);
        if (done is { Status: StudioClaim.Done })
        {
            if (done.OwnerIdentity != idKey)
            {
                throw StudioException.NotFound(notFound);
            }

            return new StudioCancelDto(kind, bookingId, true);
        }

        var booking = await _db.StudioClaims.FirstOrDefaultAsync(
            c => c.Kind == kind && c.ProviderBookingId == bookingId && c.Status == StudioClaim.Done && !c.Key.StartsWith("cancel|"), ct);
        if (booking is null && done is null || booking is not null && booking.OwnerIdentity != idKey
            || done is not null && done.OwnerIdentity != idKey)
        {
            throw StudioException.NotFound(notFound);
        }

        var source = booking ?? done!;
        var clientId = source.MindbodyClientId!;
        var classId = source.ClassId;
        var startWall = source.StartTime;

        var claim = await RunClaimedAsync(cancelKey,
            () => new StudioClaim
            {
                Kind = kind,
                OwnerIdentity = idKey,
                MindbodyClientId = clientId,
                ClassId = classId,
                SessionTypeId = source.SessionTypeId,
                LocationId = source.LocationId,
                StaffId = source.StaffId,
                StartTime = startWall,
                EndTime = source.EndTime,
                ProviderBookingId = bookingId,
            },
            async (c, takeover) =>
            {
                var zone = _zone = await _mb.SiteZoneAsync(ct);
                var wall = TimeZoneInfo.ConvertTime(startWall!.Value, zone).DateTime;
                if (kind == StudioClaim.ClassKind)
                {
                    var still = await FindClassVisitAsync(clientId, classId!.Value, new DateTimeOffset(wall, TimeSpan.Zero), ct);
                    if (still is null)
                    {
                        return; // already off the schedule
                    }

                    try
                    {
                        await _mb.CallAsync((token, t) => _mb.Client.ClassApi.RemoveClientFromClass(
                            new MbReq.ClassApi.RemoveClientFromClassOperationRequest
                            {
                                SiteId = _mb.SiteId,
                                Authorization = token,
                                Body = new Mb.RemoveClientFromClassRequest
                                {
                                    ClassId = classId.Value,
                                    ClientId = clientId,
                                },
                            }, cancellationToken: t), "cancel the class booking", ct);
                    }
                    catch (StudioException)
                    {
                        if (await TryFindClassVisitAsync(clientId, classId.Value, new DateTimeOffset(wall, TimeSpan.Zero), ct) is not null)
                        {
                            throw;
                        }
                    }
                }
                else
                {
                    try
                    {
                        await _mb.CallAsync((token, t) => _mb.Client.AppointmentApi.UpdateAppointment(
                            new MbReq.AppointmentApi.UpdateAppointmentOperationRequest
                            {
                                SiteId = _mb.SiteId,
                                Authorization = token,
                                Body = new Mb.UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                            }, cancellationToken: t), "cancel the session", ct);
                    }
                    catch (StudioException)
                    {
                        if (!await AppointmentIsCancelledAsync(bookingId, ct))
                        {
                            throw;
                        }
                    }
                }
            }, ct);

        // The booking is gone: free its key so the shopper can book the same thing again later.
        if (booking is not null)
        {
            try
            {
                _db.StudioClaims.Remove(booking);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateConcurrencyException)
            {
                // an identical cancel request already removed it
            }
        }

        _ = claim;
        return new StudioCancelDto(kind, bookingId, true);
    }

    private async Task<bool> AppointmentIsCancelledAsync(long bookingId, CancellationToken ct)
    {
        try
        {
            var page = await _mb.CallAsync((token, t) => _mb.Client.AppointmentApi.GetStaffAppointments(
                new MbReq.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestAppointmentIds = new[] { (int)bookingId },
                    RequestStartDate = Wire(DateTime.UtcNow.Date.AddYears(-1)),
                    RequestEndDate = Wire(DateTime.UtcNow.Date.AddYears(2)),
                }, cancellationToken: t), "check the session", ct);
            var found = page.Appointments?.FirstOrDefault(a => a.Id == bookingId);
            return found is null || IsCancelled(found);
        }
        catch (StudioException)
        {
            return false;
        }
    }
}
