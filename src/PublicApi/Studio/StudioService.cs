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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio features. Every Mindbody write follows one order: claim in the application's own store (a primary-key
/// insert the store refuses a second time) -> the SDK call (sent at most once) -> record the result. A write whose
/// outcome is unknown is settled by re-reading Mindbody before the request answers.
/// </summary>
public class StudioService
{
    public const int MaxPages = 20;
    public const int PageSize = 100;
    public const int MaxRangeDays = 366;
    public const int DefaultRangeDays = 7;

    /// <summary>Total budget for one HTTP request, shared by every Mindbody call it makes.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    /// <summary>A Pending/Cancelling claim older than this belongs to a request that died.</summary>
    public static readonly TimeSpan Lease = Budget * 2;
    private static readonly TimeSpan WaitForOther = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    private static readonly HashSet<string> CollectedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode",
        "MobilePhone", "ReferredBy", "HomeLocation",
    };

    private readonly CatalogContext _db;
    private readonly MindbodyApi _api;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, MindbodyApi api, SiteClock clock, ILogger<StudioService> logger)
    {
        _db = db;
        _api = api;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Runs one request's work under the single total budget, linked to the caller's cancellation.</summary>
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
            throw new StudioException(503, "The studio system took too long to answer; please try again.");
        }
    }

    // ------------------------------------------------------------------ 1. classes

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today : start).AddDays(DefaultRangeDays);
        ValidateRange(start, end);

        var now = _clock.UtcNow;
        var (classes, partial, total) = await WalkAsync(async (offset, c) =>
        {
            var response = await _api.ReadAsync((token, k) => _api.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                RequestStartDateTime = Midnight(start, zone),
                RequestEndDateTime = Midnight(end, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: k), c);
            return (response.Classes, response.PaginationResponse);
        }, ct);

        var result = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!IsAttendable(c, zone, now) || ToSite(c.StartDateTime, zone) is not { } s || ToSite(c.EndDateTime, zone) is not { } e)
            {
                continue;
            }

            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end)
            {
                continue;
            }

            result.Add(new StudioClassDto(
                c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description, s, e,
                c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name,
                c.MaxCapacity, c.TotalBooked, c.IsWaitlistAvailable == true));
        }

        result.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return new StudioClassListResponse(result, partial, total);
    }

    /// <summary>A class shoppers can attend: not cancelled, shown to consumers, and not already over.</summary>
    private static bool IsAttendable(Class c, TimeZoneInfo zone, DateTimeOffset now) =>
        c.Id is not null
        && c.IsCanceled != true
        && c.Active == true
        && ToSite(c.EndDateTime, zone) is { } end && end > now;

    // ------------------------------------------------------------------ 2. session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null || from is null || to is null)
        {
            throw StudioException.BadRequest("sessionTypeId, from and to are required.");
        }

        ValidateRange(from.Value, to.Value);
        var zone = await _clock.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(sessionTypeId.Value, ct);
        var length = SessionLength(type);

        var response = await _api.ReadAsync((token, k) => _api.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId.Value],
        }, cancellationToken: k), ct);

        // The per-type list is "the full set, not paginated"; the top-level list is the paginated merge and is not used.
        var times = response.SessionTypeActiveSessionTimes?
            .Where(s => s.SessionTypeId == sessionTypeId)
            .SelectMany(s => s.ActiveSessionTimes ?? [])
            .Select(t => TimeOnly.TryParse(t, CultureInfo.InvariantCulture, out var parsed) ? (TimeOnly?)parsed : null)
            .Where(t => t is not null).Select(t => t!.Value)
            .Distinct().OrderBy(t => t).ToList() ?? [];

        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var wall = day.ToDateTime(time);
                if (zone.IsInvalidTime(wall))
                {
                    continue; // this local time does not exist on a spring-forward day
                }

                var start = SiteClock.FromWallClock(wall, zone);
                slots.Add(new StudioSlotDto(start, SiteClock.InZone(start.AddMinutes(length), zone)));
            }
        }

        return new StudioSlotListResponse(sessionTypeId.Value, slots);
    }

    private async Task<SessionType> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        var (types, partial, _) = await WalkAsync(async (offset, c) =>
        {
            var response = await _api.ReadAsync((token, k) => _api.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: k), c);
            return (response.SessionTypes, response.PaginationResponse);
        }, ct);

        var type = types.FirstOrDefault(t => t.Id == id);
        if (type is null)
        {
            if (partial)
            {
                throw new StudioException(503, "The studio's session types could not be read completely; please try again.");
            }

            throw StudioException.NotFound($"Session type {id} is not offered.");
        }

        return type;
    }

    private static int SessionLength(SessionType type)
    {
        if (type.DefaultTimeLength is not > 0)
        {
            throw StudioException.Unprocessable($"Session type {type.Id} is not a one-to-one session with a set length.");
        }

        return type.DefaultTimeLength.Value;
    }

    // ------------------------------------------------------------------ 3. book

    public async Task<(StudioBookingDto Booking, bool Created)> BookClassAsync(string shopper, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId is null)
        {
            throw StudioException.BadRequest("classId is required.");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var client = await EnsureClientAsync(shopper, request, ct);
        var cls = await FindClassAsync(request.ClassId.Value, zone, shopperView: true, ct)
            ?? throw StudioException.NotFound($"Class {request.ClassId} is not open for booking.");
        return await BookClassCoreAsync(shopper, client.MindbodyClientId!, cls, zone, ct);
    }

    public async Task<(StudioBookingDto Booking, bool Created)> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper) || request.ClassId is null)
        {
            throw StudioException.BadRequest("shopper and classId are required.");
        }

        var shopper = request.Shopper.Trim();
        var client = await _db.StudioClients.AsNoTracking().SingleOrDefaultAsync(c => c.ShopperUserName == shopper, ct);
        if (client is not { Status: StudioClient.ReadyStatus })
        {
            throw StudioException.Unprocessable($"'{shopper}' is not a studio client yet; they become one with their first booking.");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var cls = await FindClassAsync(request.ClassId.Value, zone, shopperView: false, ct)
            ?? throw StudioException.NotFound($"Class {request.ClassId} is not in the timetable.");
        return await BookClassCoreAsync(shopper, client.MindbodyClientId!, cls, zone, ct);
    }

    private async Task<(StudioBookingDto, bool)> BookClassCoreAsync(string shopper, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = ToSite(cls.StartDateTime, zone);
        var candidate = NewBooking($"class:{shopper}:{classId}", StudioBooking.ClassKind, shopper, clientId);
        candidate.ClassId = classId;
        candidate.LocationId = cls.Location?.Id;
        candidate.StartUtc = start?.UtcDateTime;

        var (booking, previous) = await ClaimAsync(candidate, b => ClassVisitExistsAsync(b), ct);
        if (booking is null)
        {
            return (ToDto(previous!, zone, already: true), false);
        }

        long? visitId = null;
        try
        {
            var response = await _api.WriteAsync((token, k) => _api.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
            }, MindbodyApi.WriteOptions, k), ct);
            visitId = response.Visit?.Id;
        }
        catch (MindbodyRefusedException)
        {
            await ReleaseAsync(booking, previous);
            throw;
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            visitId = await SettleClassBookingAsync(booking, previous, ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(booking, previous);
            throw;
        }

        await MarkAsync(booking, StudioBooking.BookedStatus, visitId);
        return (ToDto(booking, zone, already: false), true);
    }

    public async Task<(StudioBookingDto Booking, bool Created)> BookAppointmentAsync(string shopper, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null || request.LocationId is null || request.StaffId is null || request.StartTime is null)
        {
            throw StudioException.BadRequest("sessionTypeId, locationId, staffId and startTime are required.");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(request.SessionTypeId.Value, ct);
        var length = SessionLength(type);
        if (type.ResourceRequired == true)
        {
            throw StudioException.Unprocessable($"Session type {type.Id} needs a resource and cannot be booked here.");
        }

        var locations = await ListLocationsAsync(ct);
        if (!locations.Any(l => l.Id == request.LocationId))
        {
            throw StudioException.Unprocessable($"Location {request.LocationId} is not one of the studio's locations.");
        }

        var start = SiteClock.InZone(request.StartTime.Value, zone);
        if (start <= _clock.UtcNow)
        {
            throw StudioException.Unprocessable("The session must start in the future.");
        }

        // The start must be a time a trainer is actually free for (session times alone are only start increments).
        var staffId = request.StaffId.Value;
        var day = Midnight(DateOnly.FromDateTime(start.DateTime), zone);
        var (availabilities, partial, _) = await WalkAsync(async (offset, c) =>
        {
            var response = await _api.ReadAsync((token, k) => _api.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [request.SessionTypeId.Value],
                RequestLocationIds = [request.LocationId.Value],
                RequestStaffIds = [staffId],
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: k), c);
            return (response.Availabilities, response.PaginationResponse);
        }, ct);

        // Availability times are site-local wall-clock values: compare wall clocks, never offsets.
        var wall = start.DateTime;
        var free = availabilities.Any(a =>
            a.StartDateTime is { } s && a.EndDateTime is { } e
            && a.Staff?.Id == staffId && a.Location?.Id == request.LocationId
            && s.DateTime <= wall && wall.AddMinutes(length) <= e.DateTime);
        if (!free)
        {
            if (partial)
            {
                throw new StudioException(503, "The trainer's availability could not be read completely; please try again.");
            }

            throw StudioException.Conflict("No trainer is free at that time; pick another time or trainer.");
        }

        var client = await EnsureClientAsync(shopper, request, ct);
        var candidate = NewBooking(
            $"appt:{shopper}:{staffId}:{request.LocationId}:{start.UtcDateTime:yyyyMMddTHHmm}",
            StudioBooking.AppointmentKind, shopper, client.MindbodyClientId!);
        candidate.StaffId = staffId;
        candidate.LocationId = request.LocationId;
        candidate.SessionTypeId = request.SessionTypeId;
        candidate.StartUtc = start.UtcDateTime;

        var (booking, previous) = await ClaimAsync(candidate, b => FindAppointmentAsync(b, zone), ct);
        if (booking is null)
        {
            return (ToDto(previous!, zone, already: true), false);
        }

        long? appointmentId = null;
        try
        {
            var response = await _api.WriteAsync((token, k) => _api.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = client.MindbodyClientId!,
                    LocationId = request.LocationId.Value,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = staffId,
                    StartDateTime = SiteClock.AsRequestWallClock(start.DateTime),
                    SendEmail = false,
                },
            }, MindbodyApi.WriteOptions, k), ct);
            appointmentId = response.Appointment?.Id;
        }
        catch (MindbodyRefusedException)
        {
            await ReleaseAsync(booking, previous);
            throw;
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            appointmentId = await SettleAppointmentBookingAsync(booking, previous, zone, ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(booking, previous);
            throw;
        }

        await MarkAsync(booking, StudioBooking.BookedStatus, appointmentId);
        return (ToDto(booking, zone, already: false), true);
    }

    // ------------------------------------------------------------------ 4. cancel

    public async Task<StudioBookingDto> CancelAsync(string shopper, Guid bookingId, string kind, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var booking = await _db.StudioBookings.SingleOrDefaultAsync(
            b => b.BookingId == bookingId && b.ShopperUserName == shopper && b.Kind == kind, ct);
        if (booking is null)
        {
            // Not found and not-yours look the same: a shopper learns nothing about other people's bookings.
            throw StudioException.NotFound("Booking not found.");
        }

        switch (booking.Status)
        {
            case StudioBooking.CancelledStatus:
                return ToDto(booking, zone, already: true);
            case StudioBooking.PendingStatus:
                throw StudioException.Conflict("The booking is not confirmed yet; try again in a moment.");
            case StudioBooking.CancellingStatus:
                if (_clock.UtcNow.UtcDateTime - booking.UpdatedUtc < Lease)
                {
                    var settled = await WaitForStatusAsync(booking.ClaimKey, StudioBooking.CancelledStatus, ct);
                    if (settled is not null)
                    {
                        return ToDto(settled, zone, already: true);
                    }

                    throw new StudioException(202, "The cancellation is still being processed; repeat the request shortly.");
                }

                // The request that started this cancellation died: find out what happened at Mindbody.
                return await SettleCancellationAsync(booking, zone, ct);
        }

        // Booked -> Cancelling. Two racing cancels cannot both win: the concurrency token refuses the second.
        try
        {
            await TransitionAsync(booking, StudioBooking.CancellingStatus, null);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            var current = await _db.StudioBookings.AsNoTracking().SingleAsync(b => b.ClaimKey == booking.ClaimKey, ct);
            if (current.Status == StudioBooking.CancelledStatus)
            {
                return ToDto(current, zone, already: true);
            }

            throw new StudioException(202, "The cancellation is already being processed; repeat the request shortly.");
        }

        try
        {
            if (booking.Kind == StudioBooking.ClassKind)
            {
                await _api.WriteAsync((token, k) => _api.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _api.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClientId = booking.MindbodyClientId,
                        ClassId = booking.ClassId!.Value,
                        SendEmail = false,
                    },
                }, MindbodyApi.WriteOptions, k), ct);
            }
            else
            {
                await _api.WriteAsync((token, k) => _api.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _api.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest
                    {
                        AppointmentId = booking.MindbodyReferenceId!.Value,
                        Execute = "cancel",
                        SendEmail = false,
                    },
                }, MindbodyApi.WriteOptions, k), ct);
            }
        }
        catch (MindbodyUnknownOutcomeException)
        {
            return await SettleCancellationAsync(booking, zone, ct);
        }
        catch (StudioException)
        {
            // Mindbody refused (or could not be asked): the booking stands.
            await TransitionAsync(booking, StudioBooking.BookedStatus, null);
            throw;
        }

        await TransitionAsync(booking, StudioBooking.CancelledStatus, null);
        return ToDto(booking, zone, already: false);
    }

    // ------------------------------------------------------------------ 5. trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, partial, total) = await WalkAsync(async (offset, c) =>
        {
            var response = await _api.ReadAsync((token, k) => _api.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: k), c);
            return (response.StaffMembers, response.PaginationResponse);
        }, ct);

        var trainers = staff
            .Where(s => s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new StudioTrainerDto(
                s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Bio, s.ImageUrl,
                s.ClassTeacher == true, s.AppointmentInstructor == true,
                s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country))
            .ToList();
        return new StudioTrainerListResponse(trainers, partial, total);
    }

    // ------------------------------------------------------------------ studio client (created once per shopper)

    private async Task<StudioClient> EnsureClientAsync(string shopper, NewClientDetails details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = await _db.StudioClients.AsNoTracking().SingleOrDefaultAsync(c => c.ShopperUserName == shopper, ct);
            if (row is { Status: StudioClient.ReadyStatus })
            {
                return row;
            }

            if (row is null)
            {
                var created = await CreateClientAsync(shopper, details, ct);
                if (created is not null)
                {
                    return created;
                }

                continue; // lost the race for the claim: look at what the winner left
            }

            if (_clock.UtcNow.UtcDateTime - row.CreatedUtc < Lease)
            {
                for (var waited = TimeSpan.Zero; waited < WaitForOther; waited += TimeSpan.FromMilliseconds(500))
                {
                    await Task.Delay(500, ct);
                    var now = await _db.StudioClients.AsNoTracking().SingleOrDefaultAsync(c => c.ShopperUserName == shopper, ct);
                    if (now is { Status: StudioClient.ReadyStatus })
                    {
                        return now;
                    }
                }

                throw new StudioException(202, "Your studio account is still being created; repeat the request shortly.");
            }

            // The creating request died: look for the client at Mindbody, otherwise drop the claim and start over.
            await SettleStaleClientAsync(row, ct);
        }

        throw new StudioException(503, "Your studio account could not be set up right now; please try again.");
    }

    private async Task<StudioClient?> CreateClientAsync(string shopper, NewClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(name);
            }
        }

        if (d.HomeLocationId is null) { missing.Add("homeLocationId"); }
        Need(d.FirstName, "firstName");
        Need(d.LastName, "lastName");
        Need(d.AddressLine1, "addressLine1");
        Need(d.City, "city");
        Need(d.State, "state");
        Need(d.PostalCode, "postalCode");
        if (d.BirthDate is null) { missing.Add("birthDate"); }
        Need(d.MobilePhone, "mobilePhone");
        Need(d.ReferredBy, "referredBy");
        if (missing.Count > 0)
        {
            throw StudioException.Unprocessable("This is your first studio booking; these details are required: " + string.Join(", ", missing) + ".");
        }

        if (!shopper.Contains('@'))
        {
            throw StudioException.Unprocessable("Your account name must be an e-mail address to become a studio client.");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var birth = d.BirthDate!.Value.Date;
        if (birth > _clock.UtcNow.UtcDateTime.Date || birth < _clock.UtcNow.UtcDateTime.Date.AddYears(-120))
        {
            throw StudioException.Unprocessable("birthDate is not a valid date of birth.");
        }

        var locations = await ListLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
        {
            throw StudioException.Unprocessable($"Location {d.HomeLocationId} is not one of the studio's locations.");
        }

        var referral = await _api.ReadAsync((token, k) => _api.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
        }, cancellationToken: k), ct);
        var referredBy = referral.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referredBy is null)
        {
            throw StudioException.Unprocessable("referredBy must be one of: " + string.Join(", ", referral.ReferralTypes ?? []) + ".");
        }

        var required = await _api.ReadAsync((token, k) => _api.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
        }, cancellationToken: k), ct);
        var unsupported = (required.RequiredClientFields ?? []).Where(f => !CollectedFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
        {
            throw StudioException.Unprocessable("The studio requires details this app does not collect: " + string.Join(", ", unsupported) + ".");
        }

        var claim = new StudioClient
        {
            ShopperUserName = shopper,
            HomeLocationId = d.HomeLocationId!.Value,
            Status = StudioClient.PendingStatus,
            CreatedUtc = _clock.UtcNow.UtcDateTime,
        };
        _db.StudioClients.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear();
            return null; // someone else holds the claim for this shopper
        }

        string? clientId;
        try
        {
            clientId = await FindClientIdAsync(shopper, d.FirstName!, d.LastName!, ct);
            if (clientId is null)
            {
                clientId = await AddClientAsync(shopper, d, referredBy, zone, birth, ct);
            }
        }
        catch (MindbodyUnknownOutcomeException)
        {
            clientId = await FindClientIdSettlingAsync(shopper, d.FirstName!, d.LastName!);
            if (clientId is null)
            {
                // Left Pending on purpose: the next request settles it once the lease runs out.
                throw new StudioException(503, "Your studio account could not be confirmed; please repeat the request.");
            }
        }
        catch
        {
            await DeleteClientClaimAsync(shopper);
            throw;
        }

        claim.MindbodyClientId = clientId;
        claim.Status = StudioClient.ReadyStatus;
        await _db.SaveChangesAsync(CancellationToken.None);
        return claim;
    }

    private async Task<string?> AddClientAsync(string shopper, NewClientDetails d, string referredBy, TimeZoneInfo zone, DateTime birth, CancellationToken ct)
    {
        var response = await _api.WriteAsync((token, k) => _api.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
            Body = new AddClientRequest
            {
                FirstName = d.FirstName!.Trim(),
                LastName = d.LastName!.Trim(),
                Email = shopper,
                AddressLine1 = d.AddressLine1!.Trim(),
                City = d.City!.Trim(),
                State = d.State!.Trim(),
                PostalCode = d.PostalCode!.Trim(),
                BirthDate = SiteClock.AsRequestWallClock(birth),
                MobilePhone = d.MobilePhone!.Trim(),
                ReferredBy = referredBy,
                HomeLocation = new Location { Id = d.HomeLocationId },
                SendAccountEmails = false,
                SendScheduleEmails = false,
                SendPromotionalEmails = false,
            },
        }, MindbodyApi.WriteOptions, k), ct);

        if (response.Errors is { Count: > 0 })
        {
            _logger.LogWarning("Mindbody AddClient reported {Count} follow-up error(s) with status {Status}.", response.Errors.Count, response.Status);
        }

        return string.IsNullOrWhiteSpace(response.Client?.Id) ? null : response.Client.Id;
    }

    /// <summary>An existing Mindbody client with the same name and e-mail is adopted instead of created again.</summary>
    private async Task<string?> FindClientIdAsync(string email, string first, string last, CancellationToken ct)
    {
        var duplicates = await _api.ReadAsync((token, k) => _api.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
            RequestFirstName = first.Trim(),
            RequestLastName = last.Trim(),
            RequestEmail = email,
        }, cancellationToken: k), ct);
        if (duplicates.ClientDuplicates is not { Count: > 0 })
        {
            return null;
        }

        var clients = await _api.ReadAsync((token, k) => _api.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
            RequestSearchText = email,
        }, cancellationToken: k), ct);
        return clients.Clients?.FirstOrDefault(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.FirstName?.Trim(), first.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.LastName?.Trim(), last.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>Re-reads Mindbody after a failed AddClient, on a fresh budget of its own (the request's may be spent).</summary>
    private async Task<string?> FindClientIdSettlingAsync(string email, string first, string last)
    {
        using var cts = new CancellationTokenSource(SettleBudget);
        try
        {
            return await FindClientIdAsync(email, first, last, cts.Token);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task SettleStaleClientAsync(StudioClient stale, CancellationToken ct)
    {
        using var cts = new CancellationTokenSource(SettleBudget);
        string? id = null;
        try
        {
            var email = stale.ShopperUserName;
            var clients = await _api.ReadAsync((token, k) => _api.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                RequestSearchText = email,
            }, cancellationToken: k), cts.Token);
            id = clients.Clients?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            throw new StudioException(503, "Your studio account could not be confirmed; please try again shortly.");
        }

        try
        {
            var tracked = await _db.StudioClients.SingleOrDefaultAsync(c => c.ShopperUserName == stale.ShopperUserName, ct);
            if (tracked is null)
            {
                return;
            }

            if (id is not null)
            {
                tracked.MindbodyClientId = id;
                tracked.Status = StudioClient.ReadyStatus;
            }
            else
            {
                _db.StudioClients.Remove(tracked);
            }

            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear(); // another request settled it first
        }
    }

    private async Task DeleteClientClaimAsync(string shopper)
    {
        try
        {
            var row = await _db.StudioClients.SingleOrDefaultAsync(c => c.ShopperUserName == shopper);
            if (row is not null)
            {
                _db.StudioClients.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<IReadOnlyList<Location>> ListLocationsAsync(CancellationToken ct)
    {
        var (locations, partial, _) = await WalkAsync(async (offset, c) =>
        {
            var response = await _api.ReadAsync((token, k) => _api.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: k), c);
            return (response.Locations, response.PaginationResponse);
        }, ct);

        if (partial)
        {
            throw new StudioException(503, "The studio's locations could not be read completely; please try again.");
        }

        return locations;
    }

    // ------------------------------------------------------------------ booking claims

    private StudioBooking NewBooking(string claimKey, string kind, string shopper, string clientId) => new()
    {
        ClaimKey = claimKey,
        BookingId = Guid.NewGuid(),
        Kind = kind,
        ShopperUserName = shopper,
        MindbodyClientId = clientId,
        Status = StudioBooking.PendingStatus,
        CreatedUtc = _clock.UtcNow.UtcDateTime,
        UpdatedUtc = _clock.UtcNow.UtcDateTime,
        Version = Guid.NewGuid(),
    };

    /// <summary>
    /// Takes the claim for a booking. Returns the claimed row (the caller must now call Mindbody) and the status the
    /// row had before (so a refusal can restore it), or a null row with the existing completed booking.
    /// </summary>
    private async Task<(StudioBooking? Claimed, StudioBooking? Existing)> ClaimAsync(
        StudioBooking candidate, Func<StudioBooking, Task<long?>> existsAtMindbody, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            // A copy of this row from an earlier use of the same context must not shadow the store's answer.
            foreach (var stale in _db.StudioBookings.Local.Where(b => b.ClaimKey == candidate.ClaimKey).ToList())
            {
                _db.Entry(stale).State = EntityState.Detached;
            }

            _db.StudioBookings.Add(candidate);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (candidate, null);
            }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                _db.ChangeTracker.Clear();
            }

            var existing = await _db.StudioBookings.SingleOrDefaultAsync(b => b.ClaimKey == candidate.ClaimKey, ct);
            if (existing is null)
            {
                continue; // released in between: claim again
            }

            if (existing.ShopperUserName != candidate.ShopperUserName)
            {
                throw StudioException.Conflict("That booking is held by someone else.");
            }

            switch (existing.Status)
            {
                case StudioBooking.BookedStatus:
                    return (null, existing); // a repeat of a completed booking is a success
                case StudioBooking.CancelledStatus:
                    // Booking again after a cancellation re-uses the row; the concurrency token lets only one caller do so.
                    try
                    {
                        await TransitionAsync(existing, StudioBooking.PendingStatus, null);
                        return (existing, new StudioBooking { Status = StudioBooking.CancelledStatus, ClaimKey = existing.ClaimKey });
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.ChangeTracker.Clear();
                        continue;
                    }
                case StudioBooking.CancellingStatus:
                    throw StudioException.Conflict("That booking is being cancelled; try again in a moment.");
                default: // Pending: another request is booking it right now, or died doing so
                    if (_clock.UtcNow.UtcDateTime - existing.UpdatedUtc < Lease)
                    {
                        var done = await WaitForStatusAsync(existing.ClaimKey, StudioBooking.BookedStatus, ct);
                        if (done is not null)
                        {
                            return (null, done);
                        }

                        throw new StudioException(202, "Your booking is still being processed; repeat the request shortly.");
                    }

                    var found = await SettleQuietlyAsync(() => existsAtMindbody(existing));
                    if (found is not null)
                    {
                        existing.Status = StudioBooking.BookedStatus;
                        existing.MindbodyReferenceId = found;
                        existing.Version = Guid.NewGuid();
                        existing.UpdatedUtc = _clock.UtcNow.UtcDateTime;
                        await TrySaveAsync();
                        return (null, existing);
                    }

                    _db.StudioBookings.Remove(existing);
                    await TrySaveAsync();
                    break;
            }
        }

        throw new StudioException(503, "The booking could not be claimed right now; please try again.");
    }

    private async Task<bool> TrySaveAsync()
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<StudioBooking?> WaitForStatusAsync(string claimKey, string status, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; waited < WaitForOther; waited += TimeSpan.FromMilliseconds(500))
        {
            await Task.Delay(500, ct);
            var row = await _db.StudioBookings.AsNoTracking().SingleOrDefaultAsync(b => b.ClaimKey == claimKey, ct);
            if (row is null || row.Status == status)
            {
                return row;
            }
        }

        return null;
    }

    private async Task TransitionAsync(StudioBooking booking, string status, long? referenceId)
    {
        booking.Status = status;
        booking.Version = Guid.NewGuid();
        booking.UpdatedUtc = _clock.UtcNow.UtcDateTime;
        if (referenceId is not null)
        {
            booking.MindbodyReferenceId = referenceId;
        }

        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private Task MarkAsync(StudioBooking booking, string status, long? referenceId) => TransitionAsync(booking, status, referenceId);

    /// <summary>Gives the claim up after Mindbody refused: a brand-new row is deleted, a re-booked one goes back to Cancelled.</summary>
    private async Task ReleaseAsync(StudioBooking booking, StudioBooking? previous)
    {
        try
        {
            if (previous?.Status == StudioBooking.CancelledStatus)
            {
                await TransitionAsync(booking, StudioBooking.CancelledStatus, null);
            }
            else
            {
                _db.StudioBookings.Remove(booking);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex, "Could not release the claim {ClaimKey}; it will expire by itself.", booking.ClaimKey);
        }
    }

    // ------------------------------------------------------------------ unknown outcomes

    private async Task<T?> SettleQuietlyAsync<T>(Func<Task<T?>> reread)
    {
        try
        {
            return await reread();
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            return default;
        }
    }

    /// <summary>
    /// The visit id of the client's booking in the class, or null (looks at Mindbody on a fresh budget). It reads the
    /// client's schedule for the class's day: GetClassVisits returns a class whose zero-date "LastModifiedDateTime"
    /// the SDK cannot deserialize, so it cannot be used for this.
    /// </summary>
    private async Task<long?> ClassVisitExistsAsync(StudioBooking booking)
    {
        using var cts = new CancellationTokenSource(SettleBudget);
        var zone = await _clock.GetZoneAsync(cts.Token);
        var start = SiteClock.InZone(new DateTimeOffset(DateTime.SpecifyKind(booking.StartUtc!.Value, DateTimeKind.Utc)), zone);
        var day = Midnight(DateOnly.FromDateTime(start.DateTime), zone);
        var response = await _api.ReadAsync((token, k) => _api.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
            RequestClientId = booking.MindbodyClientId,
            RequestStartDate = day,
            RequestEndDate = day,
        }, cancellationToken: k), cts.Token);
        var visit = response.Visits?.FirstOrDefault(v => v.ClassId == booking.ClassId && v.LateCancelled != true);
        return visit?.Id;
    }

    private async Task<long?> SettleClassBookingAsync(StudioBooking booking, StudioBooking? previous, Exception cause)
    {
        long? found;
        try
        {
            found = await ClassVisitExistsAsync(booking);
        }
        catch (StudioException)
        {
            // Mindbody cannot be read either: the outcome stays unknown. The claim stays Pending and is settled on the next attempt.
            throw new StudioException(503, "Your booking could not be confirmed; please repeat the request.", cause);
        }

        if (found is null)
        {
            await ReleaseAsync(booking, previous);
            throw new StudioException(503, "Your booking did not go through; please try again.", cause);
        }

        return found;
    }

    private async Task<long?> FindAppointmentAsync(StudioBooking b, TimeZoneInfo zone)
    {
        using var cts = new CancellationTokenSource(SettleBudget);
        var start = SiteClock.InZone(new DateTimeOffset(DateTime.SpecifyKind(b.StartUtc!.Value, DateTimeKind.Utc)), zone);
        var day = Midnight(DateOnly.FromDateTime(start.DateTime), zone);
        var response = await _api.ReadAsync((token, k) => _api.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _api.SiteId,
            Authorization = token,
            RequestClientId = b.MindbodyClientId,
            RequestStaffIds = b.StaffId is { } s ? [s] : null,
            RequestStartDate = day,
            RequestEndDate = day,
        }, cancellationToken: k), cts.Token);
        var wall = start.DateTime;
        var match = response.Appointments?.FirstOrDefault(a =>
            a.StartDateTime is { } st && Math.Abs((st.DateTime - wall).TotalMinutes) < 1
            && a.Status?.ToString() is not ("Cancelled" or "LateCancelled"));
        return match?.Id;
    }

    private async Task<long?> SettleAppointmentBookingAsync(StudioBooking booking, StudioBooking? previous, TimeZoneInfo zone, Exception cause)
    {
        long? found;
        try
        {
            found = await FindAppointmentAsync(booking, zone);
        }
        catch (StudioException)
        {
            throw new StudioException(503, "Your booking could not be confirmed; please repeat the request.", cause);
        }

        if (found is null)
        {
            await ReleaseAsync(booking, previous);
            throw new StudioException(503, "Your booking did not go through; please try again.", cause);
        }

        return found;
    }

    /// <summary>After a cancel whose outcome is unknown (or a request that died mid-cancel): re-read Mindbody, then settle the row.</summary>
    private async Task<StudioBookingDto> SettleCancellationAsync(StudioBooking booking, TimeZoneInfo zone, CancellationToken ct)
    {
        bool stillBooked;
        try
        {
            stillBooked = booking.Kind == StudioBooking.ClassKind
                ? await ClassVisitExistsAsync(booking) is not null
                : await FindAppointmentAsync(booking, zone) is not null;
        }
        catch (StudioException)
        {
            // Left as Cancelling: the next cancel request settles it once the lease runs out.
            throw new StudioException(503, "The cancellation could not be confirmed; please repeat the request.");
        }

        if (stillBooked)
        {
            await TransitionAsync(booking, StudioBooking.BookedStatus, null);
            throw new StudioException(503, "The cancellation did not go through; please try again.");
        }

        await TransitionAsync(booking, StudioBooking.CancelledStatus, null);
        return ToDto(booking, zone, already: false);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<Class?> FindClassAsync(int classId, TimeZoneInfo zone, bool shopperView, CancellationToken ct)
    {
        // GetClasses compares only dates, so a class is found by its id within a date range that covers the timetable.
        var today = await _clock.TodayAsync(ct);
        var (classes, _, _) = await WalkAsync(async (offset, c) =>
        {
            var response = await _api.ReadAsync((token, k) => _api.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _api.SiteId,
                Authorization = token,
                RequestClassIds = [classId],
                RequestStartDateTime = Midnight(today, zone),
                RequestEndDateTime = Midnight(today.AddDays(MaxRangeDays), zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: k), c);
            return (response.Classes, response.PaginationResponse);
        }, ct);

        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null || cls.IsCanceled == true || ToSite(cls.EndDateTime, zone) is not { } end || end <= _clock.UtcNow)
        {
            return null;
        }

        return shopperView && cls.Active != true ? null : cls;
    }

    /// <summary>
    /// The store refusing a claim or a stale write: a unique-key / concurrency failure on a relational store, or the
    /// duplicate-key ArgumentException the in-memory provider raises for the same primary-key refusal.
    /// </summary>
    private static bool IsStoreConflict(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (from > to)
        {
            throw StudioException.BadRequest("'from' must not be after 'to'.");
        }

        if (to.DayNumber - from.DayNumber > MaxRangeDays)
        {
            throw StudioException.BadRequest($"The range must not be longer than {MaxRangeDays} days.");
        }
    }

    /// <summary>
    /// Midnight of a site-local date for a QUERY parameter: Mindbody converts an offset-bearing query date into the
    /// site's zone, so it carries the site's own offset. (Body fields behave differently: see <see cref="SiteClock.AsRequestWallClock"/>.)
    /// </summary>
    private static DateTimeOffset Midnight(DateOnly date, TimeZoneInfo zone) =>
        SiteClock.FromWallClock(date.ToDateTime(TimeOnly.MinValue), zone);

    /// <summary>Mindbody's class and availability times are site-local wall-clock values: keep the wall clock, give it the site's offset.</summary>
    private static DateTimeOffset? ToSite(DateTimeOffset? mindbodyTime, TimeZoneInfo zone) =>
        mindbodyTime is { } t ? SiteClock.FromWallClock(t.DateTime, zone) : null;

    private static StudioBookingDto ToDto(StudioBooking b, TimeZoneInfo zone, bool already) => new(
        b.BookingId, b.Kind, b.Status, b.ClassId,
        b.Kind == StudioBooking.AppointmentKind ? b.MindbodyReferenceId : null,
        b.StartUtc is { } s ? SiteClock.InZone(new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)), zone) : null,
        already);

    /// <summary>
    /// Walks a Limit/Offset list to its end. The page cap is the only stop that does not depend on Mindbody;
    /// hitting it with more to read reports the result as partial rather than passing it off as complete.
    /// </summary>
    private static async Task<(List<T> Items, bool Partial, int? Total)> WalkAsync<T>(
        Func<int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var items = new List<T>();
        var offset = 0;
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (batch, info) = await fetch(offset, ct);
            total = info?.TotalResults ?? total;
            if (batch is null || batch.Count == 0)
            {
                return (items, false, total);
            }

            items.AddRange(batch);
            offset += batch.Count;
            if (total is { } t && offset >= t)
            {
                return (items, false, total);
            }

            if (total is null && batch.Count < PageSize)
            {
                return (items, false, total);
            }
        }

        return (items, true, total);
    }
}
