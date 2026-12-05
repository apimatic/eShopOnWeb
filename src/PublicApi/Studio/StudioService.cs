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
using MindbodyPublicApi.Models.Enums;
using Req = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio features: classes, session times, booking, cancelling, trainers. Mindbody is the source of
/// truth; the tables in <see cref="CatalogContext"/> only hold the claims that keep a repeated request
/// (the mobile app re-sends when it gets no answer) from creating a second client or a second booking.
/// </summary>
public class StudioService
{
    /// <summary>The most one request may take, from first byte to answer. The mobile app waits for less than a minute.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    /// <summary>A claim older than this is treated as abandoned and settled by re-reading Mindbody.</summary>
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(90);

    private const int PageSize = 200;
    private const int MaxPages = 100;
    private const int MaxSlotDays = 3660;

    private readonly MindbodyGateway _mb;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, SiteClock clock, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _clock = clock;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------------------------------------
    // Budget
    // ---------------------------------------------------------------------------------------------

    /// <summary>Runs one request inside the total time budget, linked to the caller's own cancellation.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw StudioException.Unavailable("The studio took too long to answer. Please try again.");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 1. Classes
    // ---------------------------------------------------------------------------------------------

    public async Task<StudioClassListResult> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > 366)
            throw StudioException.BadRequest("The range may cover at most 366 days.");

        var (classes, complete) = await GetClassesAsync(start, end, null, schedulingWindow: true, ct);
        var nowSite = TimeZoneInfo.ConvertTime(_clock.UtcNow, zone).DateTime;
        var list = classes
            .Where(c => IsAttendable(c, nowSite))
            .Select(c => ToClassDto(c, zone))
            .OrderBy(c => c.StartTime)
            .ToList();
        return new StudioClassListResult(list, start, end, complete);
    }

    /// <summary>A class a shopper can attend: on, shown to clients, not over, with a place left.</summary>
    private static bool IsAttendable(Class c, DateTime nowSite)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active != true) return false;
        if (c.StartDateTime.Value.DateTime <= nowSite) return false;
        if (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) return false;
        if (c.WebCapacity is not null && c.WebBooked is not null && c.WebBooked >= c.WebCapacity) return false;
        return true;
    }

    private static StudioClassDto ToClassDto(Class c, TimeZoneInfo zone)
    {
        int? spots = null;
        if (c.WebCapacity is not null && c.WebBooked is not null)
            spots = Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value);
        return new StudioClassDto(
            c.Id!.Value,
            c.ClassDescription?.Name,
            c.ClassDescription?.Description,
            SiteClock.ToSite(c.StartDateTime!.Value.DateTime, zone),
            SiteClock.ToSite(c.EndDateTime!.Value.DateTime, zone),
            c.Location?.Id,
            c.Location?.Name,
            c.Staff?.Name ?? c.Staff?.DisplayName,
            spots);
    }

    private async Task<(List<Class> Items, bool Complete)> GetClassesAsync(
        DateOnly start, DateOnly end, IReadOnlyList<int>? classIds, bool schedulingWindow, CancellationToken ct)
    {
        // Dates are sent as the site's own midnight and end of day, so the studio reads the same calendar days.
        var zone = await _clock.GetZoneAsync(ct);
        var from = SiteClock.ToSite(start.ToDateTime(TimeOnly.MinValue), zone);
        var to = SiteClock.ToSite(end.ToDateTime(new TimeOnly(23, 59, 59)), zone);
        return await WalkAsync(async (offset, ct2) =>
        {
            var r = await _mb.ReadAsync((c, t) => _mb.Client.ClassApi.GetClasses(new Req.ClassApi.GetClassesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestStartDateTime = from,
                RequestEndDateTime = to,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestClassIds = classIds,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: t), ct2);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);
    }

    /// <summary>Walks every page of a paged read. Reports whether it reached the end.</summary>
    private static async Task<(List<T> Items, bool Complete)> WalkAsync<T>(
        Func<int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var i = 0; i < MaxPages; i++)
        {
            var (items, total) = await page(offset, ct);
            if (items is null || items.Count == 0) return (all, true);
            all.AddRange(items);
            offset += items.Count;
            if (total is not null && offset >= total) return (all, true);
            if (total is null && items.Count < PageSize) return (all, true);
        }
        return (all, false);
    }

    // ---------------------------------------------------------------------------------------------
    // 2. Session times
    // ---------------------------------------------------------------------------------------------

    public async Task<StudioSlotListResult> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (from is null) throw StudioException.BadRequest("'from' is required.");
        if (to is null) throw StudioException.BadRequest("'to' is required.");
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxSlotDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxSlotDays} days.");

        var type = await GetAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var length = SessionLengthMinutes(type);
        var zone = await _clock.GetZoneAsync(ct);
        var grid = await GetStartGridAsync(type.Id!.Value, ct);

        var nowUtc = _clock.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(time);
                if (zone.IsInvalidTime(wall)) continue;   // does not exist on a clock-change day
                var start = SiteClock.ToSite(wall, zone);
                if (start <= nowUtc) continue;
                var end = TimeZoneInfo.ConvertTime(start.AddMinutes(length), zone);
                slots.Add(new StudioSlotDto(start, end));
            }
        }
        return new StudioSlotListResult(type.Id!.Value, type.Name, slots, true);
    }

    private static int SessionLengthMinutes(SessionType type)
    {
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (length is null or <= 0)
            throw new StudioException(422, "This session type has no set length, so its session times cannot be given.");
        return length.Value;
    }

    private async Task<SessionType> GetAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        var (types, complete) = await WalkAsync(async (offset, ct2) =>
        {
            var r = await _mb.ReadAsync((c, t) => _mb.Client.SiteApi.GetSessionTypes(new Req.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: t), ct2);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        var type = types.FirstOrDefault(s => s.Id == id);
        if (type is null)
        {
            if (!complete) throw StudioException.Unavailable("The studio's session types could not be read completely.");
            throw StudioException.NotFound($"Session type {id} does not exist.");
        }
        if (type.Type is null || !type.Type.Equals(Type1.Appointment))
            throw StudioException.BadRequest($"Session type {id} is not a one-to-one session.");
        if (type.ResourceRequired == true)
            throw new StudioException(422, "This session type needs a room or resource and must be booked at the front desk.");
        return type;
    }

    /// <summary>The times of day a session of this type can start (the studio's start grid).</summary>
    private async Task<List<TimeOnly>> GetStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.ReadAsync((c, t) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: t), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? r.ActiveSessionTimes;
        var grid = new SortedSet<TimeOnly>();
        foreach (var text in raw ?? [])
        {
            if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var time)) grid.Add(time);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) grid.Add(TimeOnly.FromDateTime(dt.DateTime));
            else
            {
                _logger.LogError("Unreadable session time from the studio");
                throw StudioException.Unavailable("The studio's session times could not be read.");
            }
        }
        return grid.ToList();
    }

    // ---------------------------------------------------------------------------------------------
    // 5. Trainers
    // ---------------------------------------------------------------------------------------------

    public async Task<StudioTrainerListResult> ListTrainersAsync(CancellationToken ct)
    {
        int? total = null;
        var (staff, complete) = await WalkAsync(async (offset, ct2) =>
        {
            var r = await _mb.ReadAsync((c, t) => _mb.Client.StaffApi.GetStaff(new Req.StaffApi.GetStaffOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: t), ct2);
            total = r.PaginationResponse?.TotalResults ?? total;
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

        var list = staff
            .Where(s => s.Id is not null)
            .Select(s => new StudioTrainerDto(
                s.Id!.Value, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.Country, s.PostalCode, s.Bio, s.ImageUrl,
                s.Active == true, s.ClassTeacher == true, s.AppointmentInstructor == true))
            .ToList();
        return new StudioTrainerListResult(list, total ?? list.Count, complete);
    }

    // ---------------------------------------------------------------------------------------------
    // 3 + 6. Book a class
    // ---------------------------------------------------------------------------------------------

    /// <summary>A shopper books a place in a class.</summary>
    public Task<StudioBookingResult> BookClassAsync(string userName, BookClassRequest request, CancellationToken ct)
        => BookClassCoreAsync(userName, request, request.ClassId, admin: false, createdBy: userName, ct);

    /// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
    public async Task<StudioBookingResult> AdminBookClassAsync(string adminName, AdminBookClassRequest request, CancellationToken ct)
    {
        var who = request.ShopperValue ?? throw StudioException.BadRequest("'shopper' is required.");
        var user = await _users.FindByNameAsync(who) ?? await _users.FindByEmailAsync(who);
        if (user?.UserName is null)
            throw StudioException.NotFound($"There is no shopper '{who}'.");
        return await BookClassCoreAsync(user.UserName, request, request.ClassId, admin: true, createdBy: adminName, ct);
    }

    private async Task<StudioBookingResult> BookClassCoreAsync(
        string userName, ClientDetailsInput details, int? classId, bool admin, string createdBy, CancellationToken ct)
    {
        if (classId is null) throw StudioException.BadRequest("'classId' is required.");
        var zone = await _clock.GetZoneAsync(ct);

        var cls = await FindClassAsync(classId.Value, admin, ct);
        var clientId = await EnsureClientAsync(userName, details, admin, ct);
        var start = SiteClock.ToSite(cls.StartDateTime!.Value.DateTime, zone);
        var end = SiteClock.ToSite(cls.EndDateTime!.Value.DateTime, zone);

        return await BookAsync(
            userName, StudioBooking.KindClass, classId.Value.ToString(CultureInfo.InvariantCulture), clientId, createdBy, start, end,
            findExisting: (row, t) => FindClassVisitAsync(row, t),
            createAtProvider: async (row, t) =>
            {
                var r = await _mb.WriteAsync((c, tt) => _mb.Client.ClassApi.AddClientToClass(new Req.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId.Value },
                }, cancellationToken: tt), t);
                if (r.Visit?.WaitlistEntryId is not null)
                    throw StudioException.Conflict("The class is full.");
                return r.Visit?.Id;
            },
            dto: row => new StudioBookingDto(row.BookingId!.Value, StudioBooking.KindClass, "Booked", classId, null, row.StartTime, row.EndTime),
            ct);
    }

    private async Task<Class> FindClassAsync(int classId, bool admin, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var (classes, complete) = await GetClassesAsync(today, today.AddDays(366), [classId], schedulingWindow: !admin, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
        {
            if (!complete) throw StudioException.Unavailable("The timetable could not be read completely.");
            throw StudioException.NotFound(admin
                ? $"Class {classId} is not in the timetable."
                : $"Class {classId} is not a class that can be booked.");
        }
        var nowSite = TimeZoneInfo.ConvertTime(_clock.UtcNow, zone).DateTime;
        if (admin)
        {
            if (cls.StartDateTime is null || cls.EndDateTime is null || cls.IsCanceled == true)
                throw StudioException.Conflict("The class is cancelled.");
            if (cls.StartDateTime.Value.DateTime <= nowSite)
                throw StudioException.Conflict("The class has already started.");
        }
        else if (!IsAttendable(cls, nowSite))
        {
            throw StudioException.Conflict("The class cannot be attended: it is cancelled, closed for booking, full or already started.");
        }
        return cls;
    }

    private async Task<long?> FindClassVisitAsync(StudioBooking row, CancellationToken ct)
    {
        var classId = int.Parse(row.TargetKey, CultureInfo.InvariantCulture);
        var around = (row.StartTime ?? _clock.UtcNow).DateTime.Date;
        var offset0 = row.StartTime?.Offset ?? TimeSpan.Zero;
        var (visits, _) = await WalkAsync(async (offset, ct2) =>
        {
            var r = await _mb.ReadAsync((c, t) => _mb.Client.ClientApi.GetClientSchedule(new Req.ClientApi.GetClientScheduleOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestClientId = row.MindbodyClientId,
                RequestStartDate = new DateTimeOffset(around.AddDays(-1), offset0),
                RequestEndDate = new DateTimeOffset(around.AddDays(1), offset0),
                RequestIncludeWaitlistEntries = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: t), ct2);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id is not null)?.Id;
    }

    // ---------------------------------------------------------------------------------------------
    // 3. Book a one-to-one session
    // ---------------------------------------------------------------------------------------------

    public async Task<StudioBookingResult> BookAppointmentAsync(string userName, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (request.StartTime is null) throw StudioException.BadRequest("'startTime' is required (an ISO-8601 date-time with its UTC offset).");

        var type = await GetAppointmentSessionTypeAsync(request.SessionTypeId.Value, ct);
        var length = SessionLengthMinutes(type);
        var zone = await _clock.GetZoneAsync(ct);

        var start = SiteClock.InstantToSite(request.StartTime.Value, zone);
        if (start <= _clock.UtcNow)
            throw StudioException.BadRequest("'startTime' must be in the future.");
        var wall = start.DateTime;

        var grid = await GetStartGridAsync(type.Id!.Value, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(wall)) || wall.Second != 0)
            throw StudioException.BadRequest("The studio does not start sessions of this type at that time.");

        var availability = await FindAvailabilityAsync(type.Id.Value, wall, request.StaffId, request.LocationId, ct);
        var clientId = await EnsureClientAsync(userName, request, admin: false, ct);
        var end = TimeZoneInfo.ConvertTime(start.AddMinutes(length), zone);
        var staffId = availability.Staff!.Id!.Value;
        var locationId = availability.Location!.Id!.Value;
        var target = $"{type.Id}:{wall:yyyyMMddTHHmm}";

        return await BookAsync(
            userName, StudioBooking.KindAppointment, target, clientId, userName, start, end,
            findExisting: (row, t) => FindAppointmentAsync(row, wall, type.Id.Value, staffId, t),
            createAtProvider: async (row, t) =>
            {
                var r = await _mb.WriteAsync((c, tt) => _mb.Client.AppointmentApi.AddAppointment(new Req.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = type.Id,
                        StaffId = staffId,
                        StartDateTime = new DateTimeOffset(wall, start.Offset),
                        EndDateTime = new DateTimeOffset(wall.AddMinutes(length), start.Offset),
                        StaffRequested = request.StaffId is not null,
                        PartnerExternalId = row.Reference,
                    },
                }, cancellationToken: tt), t);
                return r.Appointment?.Id;
            },
            dto: row => new StudioBookingDto(row.BookingId!.Value, StudioBooking.KindAppointment, "Booked", null, type.Id, row.StartTime, row.EndTime),
            ct);
    }

    /// <summary>The bookable window (trainer and location) that covers the wanted start time.</summary>
    private async Task<Availability> FindAvailabilityAsync(int sessionTypeId, DateTime wall, long? staffId, int? locationId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = SiteClock.ToSite(wall.Date, zone);
        var (items, complete) = await WalkAsync(async (offset, ct2) =>
        {
            var r = await _mb.ReadAsync((c, t) => _mb.Client.AppointmentApi.GetBookableItems(new Req.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = day,
                RequestEndDate = day,
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestLocationIds = locationId is null ? null : [locationId.Value],
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: t), ct2);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

        var match = items.FirstOrDefault(a =>
            a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null
            && a.StartDateTime.Value.DateTime <= wall
            && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        if (match is null)
        {
            if (!complete) throw StudioException.Unavailable("The trainers' availability could not be read completely.");
            throw StudioException.Conflict("No trainer is available for a session at that time.");
        }
        return match;
    }

    private async Task<long?> FindAppointmentAsync(StudioBooking row, DateTime wall, int sessionTypeId, long staffId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = SiteClock.ToSite(wall.Date, zone);
        var (appointments, _) = await WalkAsync(async (offset, ct2) =>
        {
            var r = await _mb.ReadAsync((c, t) => _mb.Client.AppointmentApi.GetStaffAppointments(new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestClientId = row.MindbodyClientId,
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: t), ct2);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        return appointments.FirstOrDefault(a => a.Id is not null && IsLive(a)
            && (a.PartnerExternalId == row.Reference
                || (a.SessionTypeId == sessionTypeId && a.StartDateTime?.DateTime == wall && (a.StaffId is null || a.StaffId == staffId))))?.Id;
    }

    private static bool IsLive(Appointment a)
        => a.Status is null || !(a.Status.Equals(Status.Cancelled) || a.Status.Equals(Status.LateCancelled) || a.Status.Equals(Status.NoShow));

    // ---------------------------------------------------------------------------------------------
    // The studio client
    // ---------------------------------------------------------------------------------------------

    private static string Key(string userName) => userName.Trim().ToUpperInvariant();

    /// <summary>
    /// The studio client of an eShop user, created once. The row in StudioClients is the claim: its key is
    /// the user, so a second caller cannot insert it and waits for, or adopts, the first one's result.
    /// </summary>
    private async Task<string> EnsureClientAsync(string userName, ClientDetailsInput details, bool admin, CancellationToken ct)
    {
        var key = Key(userName);
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserKey == key, ct);
        if (existing is { Status: StudioClient.Ready, MindbodyClientId: not null })
            return existing.MindbodyClientId;

        var user = await _users.FindByNameAsync(userName);
        if (user is null) throw StudioException.NotFound($"There is no shopper '{userName}'.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.Conflict("The shopper has no e-mail address, which the studio needs.");

        // Look first: a client the studio already has for this e-mail is theirs (also after this app's own records were lost).
        var found = await FindStudioClientByEmailAsync(user.Email, ct);
        if (found is not null)
        {
            await SaveClientRowAsync(key, found, user.Email, details.HomeLocationId ?? 0, ct);
            return found;
        }

        var profile = await ValidateDetailsAsync(details, user.Email, admin, ct);

        // Claim: insert the row. The primary key refuses the second caller.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var row = new StudioClient { UserKey = key, Status = StudioClient.Creating, Email = user.Email, HomeLocationId = profile.HomeLocationId };
            _db.StudioClients.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.ChangeTracker.Clear();
                var other = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserKey == key, ct);
                if (other is { Status: StudioClient.Ready, MindbodyClientId: not null })
                    return other.MindbodyClientId;
                if (DateTime.UtcNow - other.UpdatedUtc < StaleClaim)
                {
                    await Task.Delay(400, ct);   // the first caller is creating it: wait for its result
                    continue;
                }
                // Abandoned claim: settle by looking at the studio, then take it over.
                var adopted = await FindStudioClientByEmailAsync(user.Email, ct);
                if (adopted is not null)
                {
                    await SaveClientRowAsync(key, adopted, user.Email, profile.HomeLocationId, ct);
                    return adopted;
                }
                if (!await TakeOverClientClaimAsync(key, ct)) continue;
            }
            return await CreateClientAsync(key, user, profile, ct);
        }
        throw StudioException.Conflict("Your studio account is being set up. Please try again in a moment.");
    }

    private async Task<string> CreateClientAsync(string key, ApplicationUser user, ValidDetails profile, CancellationToken ct)
    {
        string? id = null;
        try
        {
            var r = await _mb.WriteAsync((c, t) => _mb.Client.ClientApi.AddClient(new Req.ClientApi.AddClientOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                Body = new AddClientRequest
                {
                    FirstName = profile.FirstName,
                    LastName = profile.LastName,
                    Email = user.Email,
                    AddressLine1 = profile.Street,
                    City = profile.City,
                    State = profile.State,
                    PostalCode = profile.PostalCode,
                    BirthDate = new DateTimeOffset(profile.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = profile.Mobile,
                    ReferredBy = profile.Referral,
                    HomeLocation = new Location { Id = profile.HomeLocationId },
                    SendAccountEmails = false,
                    SendPromotionalEmails = false,
                    SendScheduleEmails = false,
                },
            }, cancellationToken: t), ct);
            id = r.Client?.Id;
            if (r.Errors is { Count: > 0 })
                _logger.LogWarning("The studio created the client with {Count} follow-up problems", r.Errors.Count);
        }
        catch (UnknownOutcomeException)
        {
            // The studio may have created it. Look; if it is there it is ours.
            try { id = await FindStudioClientByEmailAsync(user.Email!, ct); }
            catch (StudioException) { /* leave the claim: the next caller settles it */ }
            if (id is null)
                throw StudioException.Unavailable("The studio did not confirm your account. Please try again.");
        }
        catch (StudioException)
        {
            await DeleteClientClaimAsync(key);   // the studio refused: release the claim
            throw;
        }
        if (string.IsNullOrEmpty(id))
        {
            try { id = await FindStudioClientByEmailAsync(user.Email!, ct); } catch (StudioException) { }
            if (id is null) throw StudioException.Unavailable("The studio did not confirm your account. Please try again.");
        }
        await SaveClientRowAsync(key, id, user.Email!, profile.HomeLocationId, ct);
        return id;
    }

    private async Task<string?> FindStudioClientByEmailAsync(string email, CancellationToken ct)
    {
        var (clients, _) = await WalkAsync(async (offset, ct2) =>
        {
            var r = await _mb.ReadAsync((c, t) => _mb.Client.ClientApi.GetClients(new Req.ClientApi.GetClientsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: t), ct2);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, ct);
        return clients.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id) && string.Equals(c.Email?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task SaveClientRowAsync(string key, string mindbodyId, string email, int homeLocation, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key, ct);
            if (row is null)
            {
                row = new StudioClient { UserKey = key, Email = email };
                _db.StudioClients.Add(row);
            }
            row.MindbodyClientId = mindbodyId;
            row.Status = StudioClient.Ready;
            row.Email = email;
            if (homeLocation != 0) row.HomeLocationId = homeLocation;
            row.UpdatedUtc = DateTime.UtcNow;
            row.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (Exception ex) when (IsDuplicateKey(ex) || ex is DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<bool> TakeOverClientClaimAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key, ct);
        if (row is null || row.Status != StudioClient.Creating) return false;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version++;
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

    private async Task DeleteClientClaimAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key && c.Status == StudioClient.Creating);
            if (row is not null)
            {
                _db.StudioClients.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex) when (ex is DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    private record ValidDetails(
        int HomeLocationId, string FirstName, string LastName, string Street, string City, string State,
        string PostalCode, DateOnly BirthDate, string Mobile, string Referral);

    /// <summary>Checks the details a new client must give, against what the studio itself accepts.</summary>
    private async Task<ValidDetails> ValidateDetailsAsync(ClientDetailsInput d, string email, bool admin, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (d.StreetValue is null) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDateValue is null) missing.Add("birthDate");
        if (d.MobileValue is null) missing.Add("mobilePhone");
        if (d.ReferralValue is null) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest(
                (admin ? "The shopper has no studio account yet, so the" : "This is your first booking, so the")
                + " studio needs these details as well: " + string.Join(", ", missing) + ".");

        var birth = d.BirthDateValue!.Value;
        if (birth >= await _clock.TodayAsync(ct) || birth.Year < 1900)
            throw StudioException.BadRequest("'birthDate' is not a valid date of birth.");

        var locations = await _mb.ReadAsync((c, t) => _mb.Client.SiteApi.GetLocations(new Req.SiteApi.GetLocationsOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Token,
        }, cancellationToken: t), ct);
        if (locations.Locations?.All(l => l.Id != d.HomeLocationId) != false)
            throw StudioException.BadRequest($"'homeLocationId' {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.ReadAsync((c, t) => _mb.Client.ClientApi.GetClientReferralTypes(new Req.ClientApi.GetClientReferralTypesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Token,
        }, cancellationToken: t), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferralValue, StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest(
                $"'referredBy' must be one of: {string.Join(", ", referrals.ReferralTypes ?? [])}.");

        var (first, last) = Names(d, email);
        return new ValidDetails(d.HomeLocationId!.Value, first, last, d.StreetValue!, d.City!.Trim(), d.State!.Trim(),
            d.PostalCode!.Trim(), birth, d.MobileValue!, referral);
    }

    /// <summary>
    /// The studio needs a first and a last name; the eShop identity only has a user name and an e-mail address.
    /// Use the names given, otherwise derive them from the e-mail's local part ("jane.doe@..." gives Jane Doe).
    /// </summary>
    private static (string First, string Last) Names(ClientDetailsInput d, string email)
    {
        var first = d.FirstName?.Trim();
        var last = d.LastName?.Trim();
        if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last)) return (first, last);

        var local = email.Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        string Cap(string t) => t.Length == 0 ? t : char.ToUpperInvariant(t[0]) + t[1..];
        var derivedFirst = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var derivedLast = parts.Length > 1 ? Cap(parts[^1]) : derivedFirst;
        return (string.IsNullOrEmpty(first) ? derivedFirst : first, string.IsNullOrEmpty(last) ? derivedLast : last);
    }

    // ---------------------------------------------------------------------------------------------
    // The booking claim
    // ---------------------------------------------------------------------------------------------

    private async Task<StudioBookingResult> BookAsync(
        string owner, string kind, string target, string clientId, string createdBy,
        DateTimeOffset start, DateTimeOffset end,
        Func<StudioBooking, CancellationToken, Task<long?>> findExisting,
        Func<StudioBooking, CancellationToken, Task<long?>> createAtProvider,
        Func<StudioBooking, StudioBookingDto> dto,
        CancellationToken ct)
    {
        var ownerKey = Key(owner);
        StudioBooking? row = null;
        for (var attempt = 0; attempt < 12 && row is null; attempt++)
        {
            _db.ChangeTracker.Clear();
            var latest = await _db.StudioBookings.AsNoTracking()
                .Where(b => b.OwnerKey == ownerKey && b.Kind == kind && b.TargetKey == target)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);

            var generation = 0;
            if (latest is not null)
            {
                switch (latest.Status)
                {
                    case StudioBooking.Booked:
                        return new StudioBookingResult(dto(latest), false);   // a repeat: same booking, success

                    case StudioBooking.Cancelled:
                        generation = latest.Generation + 1;
                        break;

                    default:   // Booking or Cancelling: someone else is mid-way
                        if (DateTime.UtcNow - latest.UpdatedUtc < StaleClaim)
                        {
                            await Task.Delay(400, ct);
                            continue;
                        }
                        var settled = await SettleStaleAsync(latest, findExisting, ct);
                        if (settled is not null) return new StudioBookingResult(dto(settled), false);
                        continue;
                }
            }

            var fresh = new StudioBooking
            {
                OwnerKey = ownerKey,
                Kind = kind,
                TargetKey = target,
                Generation = generation,
                Status = StudioBooking.Booking,
                MindbodyClientId = clientId,
                CreatedBy = createdBy,
                StartTime = start,
                EndTime = end,
            };
            _db.StudioBookings.Add(fresh);
            try
            {
                await _db.SaveChangesAsync(ct);
                row = fresh;
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.ChangeTracker.Clear();   // lost the claim: look again
            }
        }
        if (row is null)
            throw StudioException.Conflict("This booking is already being made. Please try again in a moment.");

        // The studio may already hold this booking (this app's own records can be lost, e.g. after a restart
        // with an in-memory database): look first, so a repeat never books the place twice.
        long? providerId;
        try { providerId = await findExisting(row, ct); }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
        if (providerId is not null)
        {
            var adopted = await MarkAsync(row, StudioBooking.Booked, providerId);
            return new StudioBookingResult(dto(adopted), false);
        }

        try
        {
            providerId = await createAtProvider(row, ct);
        }
        catch (UnknownOutcomeException)
        {
            // The studio may have booked it. Look; the row stays so that a later caller can settle it too.
            try { providerId = await findExisting(row, ct); }
            catch (StudioException) { throw StudioException.Unavailable("The studio did not confirm the booking. Please try again."); }
            if (providerId is null)
            {
                await ReleaseAsync(row);
                throw StudioException.Unavailable("The booking did not go through. Please try again.");
            }
        }
        catch (StudioException)
        {
            // Refused. If the studio already holds this very booking (a repeat after our records were lost) it is a success.
            long? already = null;
            try { already = await findExisting(row, ct); } catch (StudioException) { }
            if (already is null)
            {
                await ReleaseAsync(row);
                throw;
            }
            providerId = already;
        }

        if (providerId is null)
        {
            try { providerId = await findExisting(row, ct); } catch (StudioException) { }
            if (providerId is null)
                throw StudioException.Unavailable("The studio did not confirm the booking. Please try again.");
        }

        var booked = await MarkAsync(row, StudioBooking.Booked, providerId);
        return new StudioBookingResult(dto(booked), true);
    }

    /// <summary>A claim that nobody finished: ask the studio what happened and settle the row.</summary>
    private async Task<StudioBooking?> SettleStaleAsync(
        StudioBooking stale, Func<StudioBooking, CancellationToken, Task<long?>> findExisting, CancellationToken ct)
    {
        long? existing;
        try { existing = await findExisting(stale, ct); }
        catch (StudioException) { throw StudioException.Conflict("This booking is already being made. Please try again in a moment."); }

        if (stale.Status == StudioBooking.Booking)
        {
            if (existing is not null) return await MarkAsync(stale, StudioBooking.Booked, existing);
            await ReleaseAsync(stale);   // never reached the studio
            return null;
        }
        // Cancelling
        if (existing is not null) return await MarkAsync(stale, StudioBooking.Booked, existing);
        await MarkAsync(stale, StudioBooking.Cancelled, stale.BookingId);
        return null;
    }

    /// <summary>Moves a row to a new status. A concurrent change makes it return the row as it now stands.</summary>
    private async Task<StudioBooking> MarkAsync(StudioBooking from, string status, long? bookingId)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
                b.OwnerKey == from.OwnerKey && b.Kind == from.Kind && b.TargetKey == from.TargetKey && b.Generation == from.Generation);
            if (row is null) return from;
            row.Status = status;
            row.BookingId = bookingId ?? row.BookingId;
            row.UpdatedUtc = DateTime.UtcNow;
            row.Version++;
            try
            {
                await _db.SaveChangesAsync();
                return row;
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
            }
        }
        return from;
    }

    /// <summary>Tries to move a Booked row to Cancelling. Only one concurrent caller wins.</summary>
    private async Task<bool> TryBeginCancelAsync(StudioBooking from)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.OwnerKey == from.OwnerKey && b.Kind == from.Kind && b.TargetKey == from.TargetKey && b.Generation == from.Generation);
        if (row is null || row.Status != StudioBooking.Booked) return false;
        row.Status = StudioBooking.Cancelling;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version++;
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var tracked = await _db.StudioBookings.FirstOrDefaultAsync(b =>
                b.OwnerKey == row.OwnerKey && b.Kind == row.Kind && b.TargetKey == row.TargetKey && b.Generation == row.Generation
                && b.Status == StudioBooking.Booking);
            if (tracked is not null)
            {
                _db.StudioBookings.Remove(tracked);
                await _db.SaveChangesAsync();
            }
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    private static bool IsDuplicateKey(Exception ex)
        => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    // ---------------------------------------------------------------------------------------------
    // 4. Cancel
    // ---------------------------------------------------------------------------------------------

    public Task CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
        => CancelAsync(userName, StudioBooking.KindClass, bookingId,
            findExisting: (row, t) => FindClassVisitAsync(row, t),
            cancelAtProvider: async (row, t) =>
            {
                var classId = int.Parse(row.TargetKey, CultureInfo.InvariantCulture);
                await _mb.WriteAsync((c, tt) => _mb.Client.ClassApi.RemoveClientFromClass(new Req.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = classId,
                        ClientId = row.MindbodyClientId,
                        VisitId = row.BookingId is { } visit and <= int.MaxValue ? (int?)visit : null,
                    },
                }, cancellationToken: tt), t);
            }, ct);

    public Task CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
        => CancelAsync(userName, StudioBooking.KindAppointment, bookingId,
            findExisting: async (row, t) =>
            {
                var r = await _mb.ReadAsync((c, tt) => _mb.Client.AppointmentApi.GetStaffAppointments(new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    RequestAppointmentIds = [(int)row.BookingId!.Value],
                    RequestClientId = row.MindbodyClientId,
                    RequestStartDate = (row.StartTime ?? _clock.UtcNow).AddDays(-1),
                    RequestEndDate = (row.StartTime ?? _clock.UtcNow).AddDays(1),
                }, cancellationToken: tt), t);
                return r.Appointments?.FirstOrDefault(a => a.Id == row.BookingId && IsLive(a))?.Id;
            },
            cancelAtProvider: async (row, t) =>
            {
                await _mb.WriteAsync((c, tt) => _mb.Client.AppointmentApi.UpdateAppointment(new Req.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    Body = new UpdateAppointmentRequest { AppointmentId = row.BookingId!.Value, Execute = "cancel" },
                }, cancellationToken: tt), t);
            }, ct);

    private async Task CancelAsync(
        string userName, string kind, long bookingId,
        Func<StudioBooking, CancellationToken, Task<long?>> findExisting,
        Func<StudioBooking, CancellationToken, Task> cancelAtProvider,
        CancellationToken ct)
    {
        var ownerKey = Key(userName);
        StudioBooking? row = null;
        for (var attempt = 0; attempt < 12 && row is null; attempt++)
        {
            _db.ChangeTracker.Clear();
            // Only the caller's own bookings are found; anyone else's looks the same as one that does not exist.
            var candidate = await _db.StudioBookings.AsNoTracking()
                .Where(b => b.OwnerKey == ownerKey && b.Kind == kind && b.BookingId == bookingId)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (candidate is null)
                throw StudioException.NotFound($"You have no booking {bookingId}.");

            switch (candidate.Status)
            {
                case StudioBooking.Cancelled:
                    return;   // a repeat: already cancelled, success

                case StudioBooking.Booked:
                    if (await TryBeginCancelAsync(candidate)) row = candidate;
                    break;

                default:   // Cancelling (or Booking): someone else is mid-way
                    if (DateTime.UtcNow - candidate.UpdatedUtc < StaleClaim)
                    {
                        await Task.Delay(400, ct);
                        break;
                    }
                    await SettleStaleAsync(candidate, findExisting, ct);
                    break;
            }
        }
        if (row is null)
            throw StudioException.Conflict("This booking is already being cancelled. Please try again in a moment.");

        try
        {
            await cancelAtProvider(row, ct);
        }
        catch (UnknownOutcomeException)
        {
            long? still;
            try { still = await findExisting(row, ct); }
            catch (StudioException) { throw StudioException.Unavailable("The studio did not confirm the cancellation. Please try again."); }
            if (still is not null)
            {
                await MarkAsync(row, StudioBooking.Booked, null);
                throw StudioException.Unavailable("The cancellation did not go through. Please try again.");
            }
        }
        catch (StudioException)
        {
            // Refused. If the studio no longer has the booking it is already cancelled there: success.
            long? still = null;
            try { still = await findExisting(row, ct); } catch (StudioException) { }
            if (still is not null)
            {
                await MarkAsync(row, StudioBooking.Booked, null);
                throw;
            }
        }
        await MarkAsync(row, StudioBooking.Cancelled, null);
    }
}
