using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Mb = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features: classes, session times, bookings, cancellations, trainers.</summary>
public class StudioService
{
    /// <summary>Everything one request does, Mindbody calls included, must finish inside this.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private const int MaxSlotDays = 3660;
    private const int BookingLookAheadDays = 366;

    private readonly StudioGateway _gw;
    private readonly StudioClaims _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, StudioClaims claims, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ================================================================= budget

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "StudioTimeout", "The studio did not answer in time. Try again.", true);
        }
    }

    // ================================================================= 1. classes

    public Task<ListClassesResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var zone = await _gw.GetZoneAsync(ct);
            var today = DateOnly.FromDateTime(StudioGateway.ToStudioTime(DateTimeOffset.UtcNow, zone).DateTime);
            var first = from ?? today;
            var last = to ?? first.AddDays(7);
            if (last < first) throw StudioException.BadRequest("'to' must not be before 'from'.");

            var now = DateTimeOffset.UtcNow;
            var startAt = StudioGateway.Wire(first.ToDateTime(TimeOnly.MinValue), zone);
            var endAt = StudioGateway.Wire(last.ToDateTime(TimeOnly.MinValue), zone);
            var paged = await StudioGateway.ReadPagesAsync<Mb.Class>(async (offset, limit) =>
            {
                var res = await _gw.ReadAsync("GetClasses", c => c.Client.ClassApi.GetClasses(
                    new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                    {
                        // The studio compares the date only, so 'to' is the last day included.
                        RequestStartDateTime = startAt,
                        RequestEndDateTime = endAt,
                        // Both default to including classes shoppers cannot attend.
                        RequestHideCanceledClasses = true,
                        RequestSchedulingWindow = true,
                        RequestLimit = limit,
                        RequestOffset = offset,
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                    }, cancellationToken: ct), ct);
                return (res.Classes, res.PaginationResponse?.TotalResults);
            });
            var classes = paged.Items
                .Where(c => c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null)
                .Where(c => c.Active == true && c.IsCanceled != true)
                .Select(c => ToDto(c, zone))
                .Where(c => c.EndTime > now)
                .OrderBy(c => c.StartTime)
                .ToList();

            return new ListClassesResponse
            {
                From = first,
                To = last,
                Classes = classes,
                IsComplete = paged.IsComplete,
                TotalResults = paged.TotalResults,
            };
        }, requestAborted);

    private static StudioClassDto ToDto(Mb.Class c, TimeZoneInfo zone)
    {
        var capacity = c.WebCapacity is > 0 ? c.WebCapacity : c.MaxCapacity;
        var booked = c.WebCapacity is > 0 ? c.WebBooked : c.TotalBooked;
        int? left = capacity is null ? null : Math.Max(0, capacity.Value - (booked ?? 0));
        return new StudioClassDto
        {
            Id = c.Id!.Value,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = StudioGateway.FromStudioWallClock(c.StartDateTime!.Value, zone),
            EndTime = StudioGateway.FromStudioWallClock(c.EndDateTime!.Value, zone),
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            InstructorId = c.Staff?.Id,
            InstructorName = c.Staff?.DisplayName ?? c.Staff?.Name,
            SpotsLeft = left,
            IsFull = left == 0,
            IsWaitlistAvailable = c.IsWaitlistAvailable == true,
        };
    }

    // ================================================================= 2. session times

    public Task<ListSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber >= MaxSlotDays) throw StudioException.BadRequest($"The range must not be longer than {MaxSlotDays} days.");

            var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
            var zone = await _gw.GetZoneAsync(ct);
            var length = DurationOf(type);
            var grid = await GetGridAsync(sessionTypeId, ct);

            var slots = new List<StudioSlotDto>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var time in grid)
                {
                    var wall = day.ToDateTime(time);
                    if (zone.IsInvalidTime(wall)) continue; // does not exist on a spring-forward day
                    var start = StudioGateway.FromWallClock(wall, zone);
                    slots.Add(new StudioSlotDto
                    {
                        SessionTypeId = sessionTypeId,
                        StartTime = start,
                        EndTime = StudioGateway.ToStudioTime(start.AddMinutes(length), zone),
                    });
                }
            }

            return new ListSlotsResponse
            {
                SessionTypeId = sessionTypeId,
                SessionTypeName = type.Name,
                From = from,
                To = to,
                Slots = slots,
            };
        }, requestAborted);

    private async Task<Mb.SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _gw.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == MindbodyPublicApi.Models.Enums.Type1.Appointment);
        return type ?? throw StudioException.NotFound($"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
    }

    private static int DurationOf(Mb.SessionType type) =>
        type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value
        : type.StaffTimeLength is > 0 ? type.StaffTimeLength.Value
        : throw new StudioException(502, "StudioBadResponse", "The studio has no length for this session type.", true);

    /// <summary>The times of day a session of this type can start (the studio returns them without a date).</summary>
    private async Task<List<TimeOnly>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var res = await _gw.ReadAsync("GetActiveSessionTimes", c => c.Client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                RequestSessionTypeIds = [sessionTypeId],
                SiteId = c.SiteId,
                Authorization = c.Token,
            }, cancellationToken: ct), ct);

        var raw = res.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? [];
        var grid = new SortedSet<TimeOnly>();
        foreach (var text in raw)
        {
            if (TimeOnly.TryParse(text, out var t)) grid.Add(t);
            else if (DateTimeOffset.TryParse(text, out var dt)) grid.Add(TimeOnly.FromDateTime(dt.DateTime));
            else throw new StudioException(502, "StudioBadResponse", "The studio returned a session time that could not be read.", true);
        }
        return grid.ToList();
    }

    // ================================================================= 3. bookings

    public Task<(BookingResponse Booking, bool Replayed)> BookClassAsync(string user, BookClassRequest request, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            if (request.ClassId is null or <= 0) throw StudioException.BadRequest("classId is required.");
            var classId = request.ClassId.Value;
            var nu = StudioClaims.Normalize(user);
            var key = $"{nu}|{classId}";

            var done = await _claims.FindAsync(StudioClaim.KindClass, key, ct);
            if (done is { State: StudioClaim.StateConfirmed }) return (Replay(done), true);

            var zone = await _gw.GetZoneAsync(ct);
            var cls = await FindClassAsync(classId, zone, forShopper: true, ct);
            var clientId = await EnsureClientAsync(user, request, ct);

            var response = await BookClassCoreAsync(nu, key, clientId, cls, zone, ct);
            return response;
        }, requestAborted);

    public Task<(BookingResponse Booking, bool Replayed)> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var shopper = request.Shopper ?? request.UserName ?? request.Email;
            if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required.");
            if (request.ClassId is null or <= 0) throw StudioException.BadRequest("classId is required.");
            var nu = StudioClaims.Normalize(shopper);
            var key = $"{nu}|{request.ClassId}";

            var done = await _claims.FindAsync(StudioClaim.KindClass, key, ct);
            if (done is { State: StudioClaim.StateConfirmed }) return (Replay(done), true);

            var link = await _claims.FindAsync(StudioClaim.KindClient, nu, ct);
            if (link is not { State: StudioClaim.StateConfirmed, Reference: not null })
                throw StudioException.Unprocessable($"'{shopper}' is not a studio client yet; the shopper must make a first booking with their details.");

            var zone = await _gw.GetZoneAsync(ct);
            var cls = await FindClassAsync(request.ClassId.Value, zone, forShopper: false, ct);
            return await BookClassCoreAsync(nu, key, link.Reference, cls, zone, ct);
        }, requestAborted);

    private async Task<(BookingResponse, bool)> BookClassCoreAsync(string nu, string key, string clientId, Mb.Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = StudioGateway.FromStudioWallClock(cls.StartDateTime!.Value, zone);

        BookingResponse Build(long visitId) => new()
        {
            BookingId = visitId,
            Kind = "class",
            ClassId = classId,
            LocationId = cls.Location?.Id,
            Name = cls.ClassDescription?.Name,
            StartTime = start,
            EndTime = StudioGateway.FromStudioWallClock(cls.EndDateTime!.Value, zone),
            StaffId = cls.Staff?.Id,
        };

        async Task<WriteOutcome> Write(CancellationToken token)
        {
            var res = await _gw.WriteAsync("AddClientToClass", c => c.Client.ClassApi.AddClientToClass(
                new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    Body = new Mb.AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, cancellationToken: token), token);
            var visitId = res.Visit?.Id ?? throw new StudioUnknownOutcomeException("AddClientToClass returned no visit", null);
            return new WriteOutcome(visitId.ToString(), Serialize(Build(visitId)), classId);
        }

        async Task<WriteOutcome?> Reconcile(CancellationToken token)
        {
            var visit = (await ScheduleOfDayAsync(clientId, start, zone, token))
                .FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
            return visit?.Id is { } id ? new WriteOutcome(id.ToString(), Serialize(Build(id)), classId) : null;
        }

        var (claim, replayed) = await _claims.RunAsync(StudioClaim.KindClass, key, nu, Write, Reconcile, ct);
        return (Replay(claim), replayed);
    }

    public Task<(BookingResponse Booking, bool Replayed)> BookAppointmentAsync(string user, BookAppointmentRequest request, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            if (request.SessionTypeId is null or <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
            if (request.StartTime is null) throw StudioException.BadRequest("startTime is required.");
            var sessionTypeId = request.SessionTypeId.Value;
            var startUtc = request.StartTime.Value.ToUniversalTime();
            var nu = StudioClaims.Normalize(user);
            var key = $"{nu}|{sessionTypeId}|{startUtc:yyyyMMddTHHmmssZ}";

            var done = await _claims.FindAsync(StudioClaim.KindAppointment, key, ct);
            if (done is { State: StudioClaim.StateConfirmed }) return (Replay(done), true);

            if (startUtc <= DateTimeOffset.UtcNow) throw StudioException.BadRequest("startTime must be in the future.");

            var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
            var zone = await _gw.GetZoneAsync(ct);
            var minutes = DurationOf(type);
            var local = StudioGateway.ToStudioTime(startUtc, zone);

            var grid = await GetGridAsync(sessionTypeId, ct);
            if (local.Second != 0 || !grid.Contains(TimeOnly.FromDateTime(local.DateTime)))
                throw StudioException.BadRequest("startTime is not a time a session of this type can start. See /api/studio/slots.");

            var availability = await FindAvailabilityAsync(sessionTypeId, local, request.StaffId, request.HomeLocation, zone, ct);
            var clientId = await EnsureClientAsync(user, request, ct);
            var staffId = availability.Staff!.Id!.Value;
            var locationId = availability.Location!.Id!.Value;
            var dayStart = local;

            BookingResponse Build(long id, int? length) => new()
            {
                BookingId = id,
                Kind = "appointment",
                SessionTypeId = sessionTypeId,
                StaffId = staffId,
                LocationId = locationId,
                Name = type.Name,
                StartTime = local,
                // Mindbody's own end time comes back in an unreliable form: end = start + the session length.
                EndTime = StudioGateway.ToStudioTime(local.AddMinutes(length ?? minutes), zone),
            };

            async Task<WriteOutcome> Write(CancellationToken token)
            {
                var res = await _gw.WriteAsync("AddAppointment", c => c.Client.AppointmentApi.AddAppointment(
                    new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                    {
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                        Body = new Mb.AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = locationId,
                            SessionTypeId = sessionTypeId,
                            StaffId = staffId,
                            StartDateTime = StudioGateway.WireBody(local.DateTime),
                        },
                    }, cancellationToken: token), token);
                var id = res.Appointment?.Id ?? throw new StudioUnknownOutcomeException("AddAppointment returned no appointment", null);
                int? length = res.Appointment!.Duration is > 0 ? res.Appointment.Duration : null;
                return new WriteOutcome(id.ToString(), Serialize(Build(id, length)));
            }

            async Task<WriteOutcome?> Reconcile(CancellationToken token)
            {
                var found = (await AppointmentsOfDayAsync(clientId, dayStart, zone, null, token))
                    .FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StaffId == staffId
                        && a.StartDateTime is { } s && StudioGateway.FromStudioWallClock(s, zone) == local
                        && a.Status != MindbodyPublicApi.Models.Enums.Status.Cancelled
                        && a.Status != MindbodyPublicApi.Models.Enums.Status.LateCancelled);
                if (found?.Id is not { } id) return null;
                int? length = found.Duration is > 0 ? found.Duration : null;
                return new WriteOutcome(id.ToString(), Serialize(Build(id, length)));
            }

            var (claim, replayed) = await _claims.RunAsync(StudioClaim.KindAppointment, key, nu, Write, Reconcile, ct);
            return (Replay(claim), replayed);
        }, requestAborted);

    private async Task<Mb.Class> FindClassAsync(int classId, TimeZoneInfo zone, bool forShopper, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(StudioGateway.ToStudioTime(DateTimeOffset.UtcNow, zone).DateTime);
        var res = await _gw.ReadAsync("GetClasses", c => c.Client.ClassApi.GetClasses(
            new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
            {
                RequestClassIds = [classId],
                RequestStartDateTime = StudioGateway.Wire(today.AddDays(-1).ToDateTime(TimeOnly.MinValue), zone),
                RequestEndDateTime = StudioGateway.Wire(today.AddDays(BookingLookAheadDays).ToDateTime(TimeOnly.MinValue), zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = forShopper,
                RequestLimit = 10,
                SiteId = c.SiteId,
                Authorization = c.Token,
            }, cancellationToken: ct), ct);

        var cls = res.Classes?.FirstOrDefault(c => c.Id == classId && c.StartDateTime is not null && c.EndDateTime is not null && c.IsCanceled != true);
        if (cls is null || (forShopper && cls.Active != true))
            throw StudioException.NotFound($"Class {classId} was not found or is not open for booking.");

        if (StudioGateway.FromStudioWallClock(cls.EndDateTime!.Value, zone) <= DateTimeOffset.UtcNow)
            throw StudioException.Conflict($"Class {classId} has already finished.");

        if (cls.MaxCapacity is > 0 && cls.TotalBooked >= cls.MaxCapacity)
            throw StudioException.Conflict($"Class {classId} is full.");
        if (forShopper && cls.WebCapacity is > 0 && cls.WebBooked >= cls.WebCapacity)
            throw StudioException.Conflict($"Class {classId} is full.");

        return cls;
    }

    private async Task<Mb.Availability> FindAvailabilityAsync(int sessionTypeId, DateTimeOffset local, long? staffId, int? locationId, TimeZoneInfo zone, CancellationToken ct)
    {
        var dayStart = StudioGateway.Wire(local.Date, zone);
        var paged = await StudioGateway.ReadPagesAsync<Mb.Availability>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync("GetBookableItems", c => c.Client.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = dayStart,
                    RequestEndDate = dayStart,
                    RequestStaffIds = staffId is null ? null : [staffId.Value],
                    RequestLocationIds = locationId is null ? null : [locationId.Value],
                    RequestLimit = limit,
                    RequestOffset = offset,
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                }, cancellationToken: ct), ct);
            return (res.Availabilities, res.PaginationResponse?.TotalResults);
        });

        var wall = local.DateTime;
        var match = paged.Items.FirstOrDefault(a =>
            a.Staff?.Id is not null && a.Location?.Id is not null && a.StartDateTime is not null
            && a.StartDateTime.Value.DateTime <= wall
            && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        return match ?? throw StudioException.Conflict("No trainer is free at that time.");
    }

    // ================================================================= studio client

    private static readonly HashSet<string> KnownRequiredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
        "MobilePhone", "ReferredBy", "HomeLocation",
    };

    /// <summary>The shopper's studio client id: created once, from their eShop identity, on their first booking.</summary>
    private async Task<string> EnsureClientAsync(string user, NewClientDetails details, CancellationToken ct)
    {
        var nu = StudioClaims.Normalize(user);
        var link = await _claims.FindAsync(StudioClaim.KindClient, nu, ct);
        if (link is { State: StudioClaim.StateConfirmed, Reference: not null }) return link.Reference;

        // ---- first booking: the studio's new-client details are all required
        var missing = new List<string>();
        if (details.HomeLocation is null) missing.Add("homeLocationId");
        if (details.Street is null) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(details.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(details.State)) missing.Add("state");
        if (details.Postal is null) missing.Add("postalCode");
        if (details.Birth is null) missing.Add("birthDate");
        if (details.Mobile is null) missing.Add("mobilePhone");
        if (details.Referral is null) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("This is your first booking: the studio needs " + string.Join(", ", missing) + ".");

        var birth = details.Birth!.Value;
        if (birth > DateOnly.FromDateTime(DateTime.UtcNow) || birth.Year < 1900)
            throw StudioException.BadRequest("birthDate is not a valid date of birth.");

        var locations = await _gw.GetLocationsAsync(ct);
        var home = locations.FirstOrDefault(l => l.Id == details.HomeLocation);
        if (home is null)
            throw StudioException.BadRequest($"homeLocationId {details.HomeLocation} is not a studio location.");

        var referrals = await _gw.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, details.Referral, StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".");

        var required = await _gw.GetRequiredClientFieldsAsync(ct);
        var unsupported = required.Where(f => !KnownRequiredFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("The studio also requires " + string.Join(", ", unsupported) + ", which this app does not collect.");

        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email;
        if (string.IsNullOrWhiteSpace(email) && user.Contains('@')) email = user;
        if (string.IsNullOrWhiteSpace(email))
            throw StudioException.BadRequest("Your account has no email address, which the studio needs.");

        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(details.FirstName) ? localPart : details.FirstName.Trim();
        var lastName = string.IsNullOrWhiteSpace(details.LastName) ? "(eShop)" : details.LastName.Trim();

        async Task<WriteOutcome?> FindDuplicate(CancellationToken token)
        {
            var res = await _gw.ReadAsync("GetClientDuplicates", c => c.Client.ClientApi.GetClientDuplicates(
                new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
                {
                    RequestFirstName = firstName,
                    RequestLastName = lastName,
                    RequestEmail = email,
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                }, cancellationToken: token), token);
            var dup = res.ClientDuplicates?.FirstOrDefault(d => d.Id is not null
                && string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase));
            return dup is null ? null : new WriteOutcome(dup.Id);
        }

        async Task<WriteOutcome> Write(CancellationToken token)
        {
            // The studio creates a duplicate rather than refusing one: look first.
            var existing = await FindDuplicate(token);
            if (existing is not null) return existing;

            var res = await _gw.WriteAsync("AddClient", c => c.Client.ClientApi.AddClient(
                new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    Body = new Mb.AddClientRequest
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = email,
                        AddressLine1 = details.Street,
                        City = details.City!.Trim(),
                        State = details.State!.Trim(),
                        PostalCode = details.Postal,
                        BirthDate = new DateTimeOffset(birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = details.Mobile,
                        ReferredBy = referral,
                        HomeLocation = new Mb.Location { Id = home.Id },
                        SendScheduleEmails = false,
                        SendAccountEmails = false,
                        SendPromotionalEmails = false,
                    },
                }, cancellationToken: token), token);
            var id = res.Client?.Id ?? throw new StudioUnknownOutcomeException("AddClient returned no client id", null);
            return new WriteOutcome(id);
        }

        var (claim, _) = await _claims.RunAsync(StudioClaim.KindClient, nu, nu, Write, FindDuplicate, ct);
        return claim.Reference ?? throw new StudioException(502, "StudioBadResponse", "The studio client could not be created.", true);
    }

    // ================================================================= 4. cancel

    public Task CancelClassBookingAsync(string user, long bookingId, CancellationToken requestAborted) =>
        Bounded<bool>(async ct =>
        {
            var nu = StudioClaims.Normalize(user);
            var reference = bookingId.ToString();
            var cancelKey = $"{nu}|{reference}";

            var done = await _claims.FindAsync(StudioClaim.KindCancelClass, cancelKey, ct);
            if (done is { State: StudioClaim.StateConfirmed }) return true;

            var booking = await _claims.FindOwnAsync(StudioClaim.KindClass, nu, reference, ct);
            var link = await _claims.FindAsync(StudioClaim.KindClient, nu, ct);
            if (booking?.ClassId is null || link?.Reference is null)
                throw StudioException.NotFound($"Booking {bookingId} was not found.");

            var classId = booking.ClassId.Value;
            var clientId = link.Reference;
            var zone = await _gw.GetZoneAsync(ct);
            var start = JsonSerializer.Deserialize<BookingResponse>(booking.ResultJson!)!.StartTime;

            async Task<WriteOutcome?> Reconcile(CancellationToken token)
            {
                var still = (await ScheduleOfDayAsync(clientId, start, zone, token))
                    .Any(v => v.Id == bookingId && v.LateCancelled != true);
                return still ? null : new WriteOutcome(reference);
            }

            async Task<WriteOutcome> Write(CancellationToken token)
            {
                try
                {
                    await _gw.WriteAsync("RemoveClientFromClass", c => c.Client.ClassApi.RemoveClientFromClass(
                        new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                        {
                            SiteId = c.SiteId,
                            Authorization = c.Token,
                            Body = new Mb.RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId },
                        }, cancellationToken: token), token);
                }
                catch (StudioUnknownOutcomeException ex) when (ex.Answered2xx)
                {
                    // The studio answered 2xx: the cancel was carried out, only its reply was unreadable.
                }
                catch (StudioException)
                {
                    // The studio refused because the booking was already gone: that is a cancelled booking.
                    if (await SafeAsync(Reconcile, token) is null) throw;
                }
                return new WriteOutcome(reference);
            }

            await _claims.RunAsync(StudioClaim.KindCancelClass, cancelKey, nu, Write, Reconcile, ct, removeOnConfirm: booking);
            return true;
        }, requestAborted);

    public Task CancelAppointmentBookingAsync(string user, long bookingId, CancellationToken requestAborted) =>
        Bounded<bool>(async ct =>
        {
            var nu = StudioClaims.Normalize(user);
            var reference = bookingId.ToString();
            var cancelKey = $"{nu}|{reference}";

            var done = await _claims.FindAsync(StudioClaim.KindCancelAppointment, cancelKey, ct);
            if (done is { State: StudioClaim.StateConfirmed }) return true;

            var booking = await _claims.FindOwnAsync(StudioClaim.KindAppointment, nu, reference, ct);
            var link = await _claims.FindAsync(StudioClaim.KindClient, nu, ct);
            if (booking is null || link?.Reference is null)
                throw StudioException.NotFound($"Booking {bookingId} was not found.");

            var clientId = link.Reference;
            var zone = await _gw.GetZoneAsync(ct);
            var start = JsonSerializer.Deserialize<BookingResponse>(booking.ResultJson!)!.StartTime;

            async Task<WriteOutcome?> Reconcile(CancellationToken token)
            {
                var found = (await AppointmentsOfDayAsync(clientId, start, zone, (int)bookingId, token)).FirstOrDefault(a => a.Id == bookingId);
                if (found is null) throw new StudioException(503, "StudioUnavailable", "The appointment could not be found to confirm.", true);
                var cancelled = found.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled
                    || found.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled;
                return cancelled ? new WriteOutcome(reference) : null;
            }

            async Task<WriteOutcome> Write(CancellationToken token)
            {
                try
                {
                    await _gw.WriteAsync("UpdateAppointment", c => c.Client.AppointmentApi.UpdateAppointment(
                        new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                        {
                            SiteId = c.SiteId,
                            Authorization = c.Token,
                            Body = new Mb.UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                        }, cancellationToken: token), token);
                }
                catch (StudioUnknownOutcomeException ex) when (ex.Answered2xx)
                {
                    // The studio answered 2xx: the cancel was carried out, only its reply was unreadable.
                }
                catch (StudioException)
                {
                    // already cancelled
                    if (await SafeAsync(Reconcile, token) is null) throw;
                }
                return new WriteOutcome(reference);
            }

            await _claims.RunAsync(StudioClaim.KindCancelAppointment, cancelKey, nu, Write, Reconcile, ct, removeOnConfirm: booking);
            return true;
        }, requestAborted);

    private static async Task<WriteOutcome?> SafeAsync(Func<CancellationToken, Task<WriteOutcome?>> reconcile, CancellationToken ct)
    {
        try { return await reconcile(ct); }
        catch (Exception) { return null; }
    }

    // ================================================================= 5. trainers

    public Task<ListTrainersResponse> ListTrainersAsync(CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var paged = await StudioGateway.ReadPagesAsync<Mb.Staff>(async (offset, limit) =>
            {
                var res = await _gw.ReadAsync("GetStaff", c => c.Client.StaffApi.GetStaff(
                    new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
                    {
                        RequestIncludeInactive = true,
                        RequestLimit = limit,
                        RequestOffset = offset,
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                    }, cancellationToken: ct), ct);
                return (res.StaffMembers, res.PaginationResponse?.TotalResults);
            });

            var trainers = paged.Items
                .Where(s => s.Id is not null && (s.ClassTeacher == true || s.AppointmentInstructor == true))
                .Select(s => new StudioTrainerDto
                {
                    Id = s.Id!.Value,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    Name = s.Name,
                    DisplayName = s.DisplayName,
                    Active = s.Active == true,
                    ClassTeacher = s.ClassTeacher == true,
                    AppointmentInstructor = s.AppointmentInstructor == true,
                    Email = s.Email,
                    HomePhone = s.HomePhone,
                    MobilePhone = s.MobilePhone,
                    WorkPhone = s.WorkPhone,
                    Address = s.Address,
                    City = s.City,
                    State = s.State,
                    PostalCode = s.PostalCode,
                    Country = s.Country,
                    Bio = s.Bio,
                    ImageUrl = s.ImageUrl,
                })
                .ToList();

            return new ListTrainersResponse { Trainers = trainers, IsComplete = paged.IsComplete, TotalResults = paged.TotalResults };
        }, requestAborted);

    // ================================================================= reads shared by reconciliation

    private async Task<IReadOnlyList<Mb.VisitWithWaitlistInfo>> ScheduleOfDayAsync(string clientId, DateTimeOffset day, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = StudioGateway.Wire(day.Date, zone);
        var res = await _gw.ReadAsync("GetClientSchedule", c => c.Client.ClientApi.GetClientSchedule(
            new MindbodyPublicApi.Requests.ClientApi.GetClientScheduleOperationRequest
            {
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = start,
                RequestLimit = StudioGateway.PageSize,
                SiteId = c.SiteId,
                Authorization = c.Token,
            }, cancellationToken: ct), ct);
        if (res.PaginationResponse?.TotalResults > StudioGateway.PageSize)
            throw StudioException.Unavailable("The studio schedule is too long to confirm the booking.");
        return res.Visits ?? [];
    }

    private async Task<IReadOnlyList<Mb.Appointment>> AppointmentsOfDayAsync(string clientId, DateTimeOffset day, TimeZoneInfo zone, int? appointmentId, CancellationToken ct)
    {
        var start = StudioGateway.Wire(day.Date, zone);
        var res = await _gw.ReadAsync("GetStaffAppointments", c => c.Client.AppointmentApi.GetStaffAppointments(
            new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                RequestClientId = clientId,
                RequestAppointmentIds = appointmentId is null ? null : [appointmentId.Value],
                RequestStartDate = start,
                RequestEndDate = start,
                RequestLimit = StudioGateway.PageSize,
                SiteId = c.SiteId,
                Authorization = c.Token,
            }, cancellationToken: ct), ct);
        if (res.PaginationResponse?.TotalResults > StudioGateway.PageSize)
            throw StudioException.Unavailable("The studio schedule is too long to confirm the booking.");
        return res.Appointments ?? [];
    }

    // ================================================================= helpers

    private static readonly JsonSerializerOptions Json = new();

    private static string Serialize(BookingResponse booking) => JsonSerializer.Serialize(booking, Json);

    private static BookingResponse Replay(StudioClaim claim) =>
        JsonSerializer.Deserialize<BookingResponse>(claim.ResultJson!, Json)!;
}
