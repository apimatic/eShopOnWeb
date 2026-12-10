using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features. Every Mindbody call goes through <see cref="MindbodyGateway"/>.</summary>
public sealed class StudioService
{
    private const int MAX_RANGE_DAYS = 366;
    private static readonly TimeSpan PendingPoll = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PendingStale = TimeSpan.FromSeconds(30);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioReference _ref;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, MindbodyGateway gw, StudioReference reference,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _db = db;
        _gw = gw;
        _ref = reference;
        _users = users;
        _logger = logger;
    }

    // ================================================================ 1. classes

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, string? userName, CancellationToken ct)
    {
        var zone = await _ref.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(StudioReference.InSite(DateTimeOffset.UtcNow, zone).DateTime);
        var (start, end) = ResolveRange(from, to, today, defaultSpanDays: 7);

        string? clientId = null;
        if (!string.IsNullOrEmpty(userName))
        {
            var sc = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (sc?.Status == StudioClient.READY) clientId = sc.MindbodyClientId;
        }

        var (classes, complete) = await _gw.PageAsync(
            (offset, limit) => _gw.CallAsync("GetClasses", token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestStartDateTime = WireDay(start, false),
                RequestEndDateTime = WireDay(end, true),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.Classes, r => r.PaginationResponse?.TotalResults);

        var now = DateTimeOffset.UtcNow;
        var rangeStart = StudioReference.FromLocal(start.ToDateTime(TimeOnly.MinValue), zone);
        var rangeEnd = StudioReference.FromLocal(end.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);

        var result = new StudioClassListResponse { IsComplete = complete };
        foreach (var c in classes)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
            if (c.IsCanceled == true || c.Active == false) continue;
            if (clientId is not null && c.IsAvailable == false) continue;
            if (IsFull(c)) continue;
            var s = StudioReference.ToInstant(c.StartDateTime.Value, zone);
            var e = StudioReference.ToInstant(c.EndDateTime.Value, zone);
            if (e <= now || s < rangeStart || s >= rangeEnd) continue;
            result.Classes.Add(ToDto(c, s, e, zone));
        }
        result.Classes = result.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return result;
    }

    // ================================================================ 2. session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw new StudioException(400, "sessionTypeId is required.");
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw new StudioException(400, "from and to dates are required.");

        var zone = await _ref.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(StudioReference.InSite(DateTimeOffset.UtcNow, zone).DateTime);
        var (start, end) = ResolveRange(from, to, today, defaultSpanDays: 0);
        var sessionType = await RequireAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var length = sessionType.DefaultTimeLength ?? 0;
        if (length <= 0) throw new StudioException(409, "That session type has no length set, so its times cannot be listed.");

        var response = await _gw.CallAsync("GetActiveSessionTimes", token => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
            }, cancellationToken: ct), ct);

        var grid = response.SessionTypeActiveSessionTimes?
            .Where(x => x.SessionTypeId == sessionTypeId)
            .SelectMany(x => x.ActiveSessionTimes ?? Array.Empty<string>())
            .Select(ParseTimeOfDay).Distinct().OrderBy(t => t).ToList() ?? new List<TimeSpan>();

        var now = DateTimeOffset.UtcNow;
        var result = new StudioSlotListResponse { SessionTypeId = sessionTypeId.Value, SessionTypeName = sessionType.Name };
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var tod in grid)
            {
                var local = day.ToDateTime(TimeOnly.MinValue) + tod;
                if (zone.IsInvalidTime(local)) continue;
                var s = StudioReference.FromLocal(local, zone);
                if (s <= now) continue;
                result.Slots.Add(new StudioSlotDto { StartTime = s, EndTime = s.AddMinutes(length).ToOffset(s.Offset) });
            }
        }
        return result;
    }

    // ================================================================ 3. book

    public async Task<StudioBookingDto> BookClassAsync(string user, StudioClassBookingBody body, CancellationToken ct)
    {
        if (body.ClassId <= 0) throw new StudioException(400, "classId is required.");
        var key = body.ClassId.ToString(CultureInfo.InvariantCulture);

        var existing = await FindBookingAsync(StudioBooking.CLASS, user, key, ct);
        if (existing?.Status == StudioBooking.BOOKED) return ToDto(existing);

        var zone = await _ref.GetZoneAsync(ct);
        var cls = await LoadClassAsync(body.ClassId, zone, adminMode: false, ct);
        var clientId = await EnsureClientAsync(user, body, ct);
        return await BookClassCoreAsync(user, clientId, cls, zone, ct);
    }

    public async Task<StudioBookingDto> BookClassForShopperAsync(string? shopper, int classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "shopper is required.");
        if (classId <= 0) throw new StudioException(400, "classId is required.");
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == shopper, ct);
        if (client is null || client.Status != StudioClient.READY || string.IsNullOrEmpty(client.MindbodyClientId))
            throw new StudioException(404, $"'{shopper}' is not a studio client yet; the shopper has to make a first booking in the app.");

        var key = classId.ToString(CultureInfo.InvariantCulture);
        var existing = await FindBookingAsync(StudioBooking.CLASS, shopper, key, ct);
        if (existing?.Status == StudioBooking.BOOKED) return ToDto(existing);

        var zone = await _ref.GetZoneAsync(ct);
        var cls = await LoadClassAsync(classId, zone, adminMode: true, ct);
        return await BookClassCoreAsync(shopper, client.MindbodyClientId!, cls, zone, ct);
    }

    public async Task<StudioBookingDto> BookAppointmentAsync(string user, StudioAppointmentBookingBody body, CancellationToken ct)
    {
        if (body.SessionTypeId <= 0) throw new StudioException(400, "sessionTypeId is required.");
        if (body.LocationId <= 0) throw new StudioException(400, "locationId is required.");
        if (body.StartTime == default) throw new StudioException(400, "startTime is required.");

        var zone = await _ref.GetZoneAsync(ct);
        var start = body.StartTime;
        var localStart = StudioReference.InSite(start, zone);
        var key = string.Join("|", body.SessionTypeId, body.LocationId, start.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));

        var existing = await FindBookingAsync(StudioBooking.APPOINTMENT, user, key, ct);
        if (existing?.Status == StudioBooking.BOOKED) return ToDto(existing);

        if (start <= DateTimeOffset.UtcNow) throw new StudioException(409, "That time has already passed.");
        var sessionType = await RequireAppointmentSessionTypeAsync(body.SessionTypeId, ct);
        var locations = await _ref.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != body.LocationId)) throw new StudioException(400, "Unknown locationId.");

        // The time must be one the studio offers right now (bookable item for that day), not just a grid time.
        var day = localStart.DateTime.Date;
        var (items, complete) = await _gw.PageAsync(
            (offset, limit) => _gw.CallAsync("GetBookableItems", token => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestSessionTypeIds = new[] { body.SessionTypeId },
                RequestLocationIds = new[] { body.LocationId },
                RequestStaffIds = body.StaffId is null ? null : new[] { body.StaffId.Value },
                RequestStartDate = WireDay(DateOnly.FromDateTime(day), false),
                RequestEndDate = WireDay(DateOnly.FromDateTime(day), true),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.Availabilities, r => r.PaginationResponse?.TotalResults);

        var wall = localStart.DateTime;
        var match = items.FirstOrDefault(a =>
            a.StartDateTime is not null && a.StartDateTime.Value.DateTime <= wall &&
            wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime &&
            (body.StaffId is null || a.Staff?.Id == body.StaffId));
        if (match is null)
        {
            if (!complete) throw new StudioException(503, "Availability could not be fully checked, try again.");
            throw new StudioException(409, "That time is not available for this session.");
        }
        var staffId = body.StaffId ?? match.Staff?.Id;
        if (staffId is null) throw new StudioException(409, "No trainer is free at that time.");

        var length = sessionType.DefaultTimeLength ?? 0;
        if (length <= 0 && match.StartDateTime is not null && match.EndDateTime is not null)
            length = (int)(match.EndDateTime.Value.DateTime - match.StartDateTime.Value.DateTime).TotalMinutes;
        if (length <= 0) throw new StudioException(409, "That session type has no length set.");
        var end = localStart.AddMinutes(length);

        var clientId = await EnsureClientAsync(user, body, ct, fallbackHomeLocation: body.LocationId);

        var (row, already) = await ClaimBookingAsync(StudioBooking.APPOINTMENT, user, key, clientId, ct, r =>
        {
            r.SessionTypeId = body.SessionTypeId;
            r.LocationId = body.LocationId;
            r.StartTime = localStart;
            r.EndTime = end;
        });
        if (already) return ToDto(row);

        row.PartnerExternalId ??= Guid.NewGuid().ToString("N");
        try
        {
            var response = await _gw.CallAsync("AddAppointment", token => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = body.LocationId,
                    SessionTypeId = body.SessionTypeId,
                    StaffId = staffId,
                    StartDateTime = StudioReference.FromLocal(wall, zone),
                    EndDateTime = StudioReference.FromLocal(end.DateTime, zone),
                    PartnerExternalId = row.PartnerExternalId,
                    ApplyPayment = false,
                    SendEmail = false,
                },
            }, cancellationToken: ct), ct);

            var id = response.Appointment?.Id;
            if (id is null) throw new StudioUnknownOutcomeException(502, "The studio service did not confirm the booking.");
            await MarkBookedAsync(row, id.Value);
            return ToDto(row);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var found = await SettleAsync(token => FindAppointmentByReferenceAsync(clientId, row.PartnerExternalId!, localStart, zone, token));
            if (found?.Id is not null)
            {
                _logger.LogInformation("Appointment booking settled by re-reading after an unknown outcome");
                await MarkBookedAsync(row, found.Id.Value);
                return ToDto(row);
            }
            _logger.LogWarning("Appointment booking outcome is unknown and could not be settled yet");
            throw new StudioUnknownOutcomeException(ex.Status, "We could not confirm the booking; please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    // ================================================================ 4. cancel

    public async Task<StudioBookingDto> CancelClassBookingAsync(string user, long bookingId, CancellationToken ct)
    {
        var row = await FindOwnedAsync(StudioBooking.CLASS, user, bookingId, ct);
        if (row.Status == StudioBooking.CANCELLED) return ToDto(row);
        var clientId = await RequireClientIdAsync(user, ct);
        var zone = await _ref.GetZoneAsync(ct);
        if (await TryBeginCancelAsync(row, ct)) return ToDto(row);

        if (bookingId is > int.MaxValue or < 1) throw new StudioException(404, "No such booking.");
        try
        {
            await _gw.CallAsync("RemoveClientFromClass", token => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = row.ClassId!.Value,
                    ClientId = clientId,
                    VisitId = (int)bookingId,
                    SendEmail = false,
                },
            }, cancellationToken: ct), ct);
            await SetStatusAsync(row, StudioBooking.CANCELLED);
            return ToDto(row);
        }
        catch (StudioException ex)
        {
            // Refused or unknown: if the visit is gone anyway, the cancel is done (also covers a retry after success).
            var visit = await SettleAsync(token => FindClassVisitAsync(clientId, row.ClassId!.Value, row.StartTime!.Value, zone, token), allowFail: true);
            if (visit.Settled && visit.Value is null)
            {
                await SetStatusAsync(row, StudioBooking.CANCELLED);
                return ToDto(row);
            }
            if (ex is not StudioUnknownOutcomeException)
                await SetStatusAsync(row, StudioBooking.BOOKED);
            throw;
        }
    }

    public async Task<StudioBookingDto> CancelAppointmentBookingAsync(string user, long bookingId, CancellationToken ct)
    {
        var row = await FindOwnedAsync(StudioBooking.APPOINTMENT, user, bookingId, ct);
        if (row.Status == StudioBooking.CANCELLED) return ToDto(row);
        var clientId = await RequireClientIdAsync(user, ct);
        var zone = await _ref.GetZoneAsync(ct);
        if (await TryBeginCancelAsync(row, ct)) return ToDto(row);

        try
        {
            await _gw.CallAsync("UpdateAppointment", token => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, cancellationToken: ct), ct);
            await SetStatusAsync(row, StudioBooking.CANCELLED);
            return ToDto(row);
        }
        catch (StudioException ex)
        {
            var found = await SettleAsync(token => FindAppointmentByIdAsync(clientId, bookingId, row.StartTime!.Value, zone, token), allowFail: true);
            var gone = found.Settled && (found.Value is null || IsCancelled(found.Value.Status));
            if (gone)
            {
                await SetStatusAsync(row, StudioBooking.CANCELLED);
                return ToDto(row);
            }
            if (ex is not StudioUnknownOutcomeException)
                await SetStatusAsync(row, StudioBooking.BOOKED);
            throw;
        }
    }

    // ================================================================ 5. trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, complete) = await _gw.PageAsync(
            (offset, limit) => _gw.CallAsync("GetStaff", token => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.StaffMembers, r => r.PaginationResponse?.TotalResults);

        var result = new StudioTrainerListResponse { IsComplete = complete };
        foreach (var s in staff)
        {
            if (s.AppointmentInstructor == false && s.ClassTeacher == false) continue; // not a trainer
            result.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, Name = s.Name, DisplayName = s.DisplayName,
                Active = s.Active, AppointmentInstructor = s.AppointmentInstructor, ClassTeacher = s.ClassTeacher,
                Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Bio = s.Bio, ImageUrl = s.ImageUrl,
            });
        }
        return result;
    }

    // ================================================================ studio client (created once per shopper)

    private async Task<string> EnsureClientAsync(string user, StudioClientDetails d, CancellationToken ct, int? fallbackHomeLocation = null)
    {
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
        if (existing is { Status: StudioClient.READY, MindbodyClientId: not null })
            return existing.MindbodyClientId;

        var homeLocation = d.HomeLocationId ?? fallbackHomeLocation;
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(d.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(d.LastName)) missing.Add("lastName");
        if (homeLocation is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");

        var dob = d.DateOfBirth!.Value;
        if (dob >= DateOnly.FromDateTime(DateTime.UtcNow) || dob.Year < 1900)
            throw new StudioException(400, "dateOfBirth is not a valid date.");
        if (d.MobilePhone!.Count(char.IsDigit) < 7)
            throw new StudioException(400, "mobilePhone is not a valid phone number.");

        var locations = await _ref.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != homeLocation))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        var referral = (await _ref.GetReferralTypesAsync(ct))
            .FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", await _ref.GetReferralTypesAsync(ct)) + ".");

        var email = (await _users.FindByNameAsync(user))?.Email;
        if (string.IsNullOrWhiteSpace(email) && user.Contains('@')) email = user;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(400, "Your account has no email address, which the studio needs.");

        // Claim: the primary key (user name) refuses a second concurrent creation.
        StudioClient row;
        var claim = new StudioClient { UserName = user, Status = StudioClient.CREATING, HomeLocationId = homeLocation!.Value };
        if (await TryInsertAsync(claim, ct))
        {
            row = claim;
        }
        else
        {
            var deadline = DateTime.UtcNow + PendingPoll;
            while (true)
            {
                var other = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
                if (other is { Status: StudioClient.READY, MindbodyClientId: not null }) return other.MindbodyClientId;
                if (other is null || DateTime.UtcNow >= deadline || DateTime.UtcNow - other.CreatedUtc > PendingStale) break;
                await Task.Delay(400, ct);
            }
            row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == user, ct)
                  ?? throw new StudioException(409, "Please try again.");
            if (row.Status == StudioClient.READY && row.MindbodyClientId is not null) return row.MindbodyClientId;
        }

        try
        {
            var clientId = await FindOrCreateClientAsync(d, email!, referral, homeLocation.Value, dob, ct);
            row.MindbodyClientId = clientId;
            row.Status = StudioClient.READY;
            row.HomeLocationId = homeLocation.Value;
            row.Version = Guid.NewGuid();
            await _db.SaveChangesAsync(CancellationToken.None);
            return clientId;
        }
        catch (StudioUnknownOutcomeException)
        {
            // The claim stays 'Creating'; the next attempt re-reads Mindbody by name and email before creating again.
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<string> FindOrCreateClientAsync(StudioClientDetails d, string email, string referral, int homeLocation, DateOnly dob, CancellationToken ct)
    {
        async Task<string?> LookUp(CancellationToken c)
        {
            var dupes = await _gw.CallAsync("GetClientDuplicates", token => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestFirstName = d.FirstName!.Trim(),
                RequestLastName = d.LastName!.Trim(),
                RequestEmail = email,
            }, cancellationToken: c), c);
            return dupes.ClientDuplicates?.FirstOrDefault(x => !string.IsNullOrEmpty(x.Id))?.Id;
        }

        var found = await LookUp(ct);
        if (found is not null)
        {
            _logger.LogInformation("Linked the shopper to an existing studio client");
            return found;
        }

        try
        {
            var response = await _gw.CallAsync("AddClient", token => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new AddClientRequest
                {
                    FirstName = d.FirstName!.Trim(),
                    LastName = d.LastName!.Trim(),
                    Email = email,
                    AddressLine1 = d.StreetAddress!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(dob.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = referral,
                    HomeLocation = new Location { Id = homeLocation },
                    SendAccountEmails = false,
                    SendScheduleEmails = false,
                    SendPromotionalEmails = false,
                },
            }, cancellationToken: ct), ct);
            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new StudioUnknownOutcomeException(502, "The studio service did not confirm the new client.");
            return id!;
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var settled = await SettleAsync(token => LookUp(token));
            if (settled is not null) return settled;
            throw new StudioUnknownOutcomeException(ex.Status, "We could not confirm your studio profile; please try again.", ex);
        }
    }

    // ================================================================ class booking core

    private async Task<StudioBookingDto> BookClassCoreAsync(string user, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = StudioReference.ToInstant(cls.StartDateTime!.Value, zone);
        var end = StudioReference.ToInstant(cls.EndDateTime!.Value, zone);
        var key = cls.Id!.Value.ToString(CultureInfo.InvariantCulture);

        var (row, already) = await ClaimBookingAsync(StudioBooking.CLASS, user, key, clientId, ct, r =>
        {
            r.ClassId = cls.Id;
            r.LocationId = cls.Location?.Id;
            r.StartTime = StudioReference.InSite(start, zone);
            r.EndTime = StudioReference.InSite(end, zone);
        });
        if (already) return ToDto(row);

        try
        {
            var response = await _gw.CallAsync("AddClientToClass", token => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = cls.Id.Value, SendEmail = false },
            }, cancellationToken: ct), ct);

            var visit = response.Visit;
            if (visit?.WaitlistEntryId is not null)
            {
                await ReleaseAsync(row);
                throw new StudioException(409, "The class is full.");
            }
            if (visit?.Id is null) throw new StudioUnknownOutcomeException(502, "The studio service did not confirm the booking.");
            await MarkBookedAsync(row, visit.Id.Value);
            return ToDto(row);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var found = await SettleAsync(token => FindClassVisitAsync(clientId, cls.Id.Value, row.StartTime!.Value, zone, token));
            if (found?.Id is not null)
            {
                _logger.LogInformation("Class booking settled by re-reading after an unknown outcome");
                await MarkBookedAsync(row, found.Id.Value);
                return ToDto(row);
            }
            _logger.LogWarning("Class booking outcome is unknown and could not be settled yet");
            throw new StudioUnknownOutcomeException(ex.Status, "We could not confirm the booking; please try again.", ex);
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException && row.Status == StudioBooking.PENDING)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    /// <summary>
    /// Writes the claim for a booking. Returns <c>already = true</c> when the shopper's booking is complete
    /// (a retried request), otherwise the row this request now owns.
    /// </summary>
    private async Task<(StudioBooking Row, bool Already)> ClaimBookingAsync(string kind, string user, string key, string clientId,
        CancellationToken ct, Action<StudioBooking> fill)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var claim = new StudioBooking { Kind = kind, UserName = user, TargetKey = key, Status = StudioBooking.PENDING };
            fill(claim);
            if (await TryInsertAsync(claim, ct)) return (claim, false);

            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == user && b.TargetKey == key, ct);
            if (row is null) continue;

            switch (row.Status)
            {
                case StudioBooking.BOOKED:
                    return (row, true);
                case StudioBooking.CANCELLING:
                    throw new StudioException(409, "That booking is being cancelled.");
                case StudioBooking.CANCELLED:
                    fill(row);
                    row.Status = StudioBooking.PENDING;
                    row.MindbodyId = null;
                    row.PartnerExternalId = null;
                    row.CreatedUtc = DateTime.UtcNow;
                    row.Version = Guid.NewGuid();
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                        return (row, false);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.Entry(row).State = EntityState.Detached;
                        continue; // somebody else re-claimed it; look again
                    }
                case StudioBooking.PENDING:
                    // Another request (or a crashed one) holds the claim: wait for it, then take it over.
                    var deadline = DateTime.UtcNow + PendingPoll;
                    while (DateTime.UtcNow < deadline && DateTime.UtcNow - row.CreatedUtc < PendingStale)
                    {
                        await Task.Delay(400, ct);
                        var fresh = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == user && b.TargetKey == key, ct);
                        if (fresh is null || fresh.Status != StudioBooking.PENDING) break;
                    }
                    _db.Entry(row).State = EntityState.Detached;
                    row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == user && b.TargetKey == key, ct);
                    if (row is null) continue;
                    if (row.Status == StudioBooking.BOOKED) return (row, true);
                    if (row.Status != StudioBooking.PENDING) continue;
                    row.CreatedUtc = DateTime.UtcNow;
                    row.Version = Guid.NewGuid();
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                        return (row, false);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.Entry(row).State = EntityState.Detached;
                        continue;
                    }
            }
        }
        throw new StudioException(409, "The booking is being processed, please try again.");
    }

    // ================================================================ helpers: ledger

    /// <summary>Inserts a row; false when the primary key already exists (the claim was lost).</summary>
    private async Task<bool> TryInsertAsync<T>(T entity, CancellationToken ct) where T : class
    {
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(entity).State = EntityState.Detached;
            var keyValues = _db.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties
                .Select(p => p.PropertyInfo!.GetValue(entity)).ToArray();
            if (await _db.FindAsync<T>(keyValues!) is { } other)
            {
                _db.Entry(other).State = EntityState.Detached;
                return false;
            }
            throw;
        }
    }

    private Task<StudioBooking?> FindBookingAsync(string kind, string user, string key, CancellationToken ct) =>
        _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == user && b.TargetKey == key, ct);

    private async Task<StudioBooking> FindOwnedAsync(string kind, string user, long bookingId, CancellationToken ct) =>
        await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.UserName == user && b.MindbodyId == bookingId, ct)
        ?? throw new StudioException(404, "No such booking.");

    private async Task<string> RequireClientIdAsync(string user, CancellationToken ct)
    {
        var c = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == user, ct);
        return c?.MindbodyClientId ?? throw new StudioException(404, "No such booking.");
    }

    /// <summary>Booked/Cancelling to Cancelling. Returns true when it was cancelled in the meantime.</summary>
    private async Task<bool> TryBeginCancelAsync(StudioBooking row, CancellationToken ct)
    {
        if (row.Status == StudioBooking.CANCELLING) return false;
        row.Status = StudioBooking.CANCELLING;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
            return false;
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(row).ReloadAsync(ct);
            return row.Status == StudioBooking.CANCELLED;
        }
    }

    private async Task MarkBookedAsync(StudioBooking row, long mindbodyId)
    {
        row.MindbodyId = mindbodyId;
        row.Status = StudioBooking.BOOKED;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SetStatusAsync(StudioBooking row, string status)
    {
        row.Status = status;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync<T>(T row) where T : class
    {
        try
        {
            _db.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not release a claim");
        }
    }

    // ================================================================ helpers: settle unknown outcomes

    /// <summary>Re-reads Mindbody with a budget of its own (the request's budget may be spent). Null when it cannot answer.</summary>
    private async Task<T?> SettleAsync<T>(Func<CancellationToken, Task<T?>> reread)
    {
        var r = await SettleAsync(reread, allowFail: true);
        return r.Settled ? r.Value : default;
    }

    private async Task<(bool Settled, T? Value)> SettleAsync<T>(Func<CancellationToken, Task<T?>> reread, bool allowFail)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return (true, await reread(cts.Token));
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogWarning("Could not settle an unknown outcome by re-reading: {Failure}", ex.GetType().Name);
            return (false, default);
        }
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = StudioReference.InSite(start, zone).DateTime.Date;
        var (visits, _) = await _gw.PageAsync(
            (offset, limit) => _gw.CallAsync("GetClientSchedule", token => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestClientId = clientId,
                RequestStartDate = WireDay(DateOnly.FromDateTime(day.AddDays(-1)), false),
                RequestEndDate = WireDay(DateOnly.FromDateTime(day.AddDays(1)), true),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.Visits, r => r.PaginationResponse?.TotalResults);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && !IsCancelled(v.AppointmentStatus));
    }

    private async Task<Appointment?> FindAppointmentByReferenceAsync(string clientId, string reference, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct) =>
        (await ReadAppointmentsAsync(clientId, null, start, zone, ct)).FirstOrDefault(a => a.PartnerExternalId == reference);

    private async Task<Appointment?> FindAppointmentByIdAsync(string clientId, long id, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct) =>
        (await ReadAppointmentsAsync(clientId, id, start, zone, ct)).FirstOrDefault(a => a.Id == id);

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, long? id, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = StudioReference.InSite(start, zone).DateTime.Date;
        IReadOnlyList<int>? ids = id is > 0 and <= int.MaxValue ? new[] { (int)id.Value } : null;
        var (items, _) = await _gw.PageAsync(
            (offset, limit) => _gw.CallAsync("GetStaffAppointments", token => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = WireDay(DateOnly.FromDateTime(day.AddDays(-1)), false),
                RequestEndDate = WireDay(DateOnly.FromDateTime(day.AddDays(1)), true),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct),
            r => r.Appointments, r => r.PaginationResponse?.TotalResults);
        return items;
    }

    private static bool IsCancelled(AppointmentStatus? s) =>
        s is not null && (s == AppointmentStatus.Cancelled || s == AppointmentStatus.LateCancelled);

    private static bool IsCancelled(Status? s) =>
        s is not null && (s == Status.Cancelled || s == Status.LateCancelled);

    // ================================================================ helpers: classes, sessions, dates

    private async Task<Class> LoadClassAsync(int classId, TimeZoneInfo zone, bool adminMode, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(StudioReference.InSite(DateTimeOffset.UtcNow, zone).DateTime);
        var response = await _gw.CallAsync("GetClasses", token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            Authorization = token,
            SiteId = _gw.SiteId,
            RequestClassIds = new[] { classId },
            RequestStartDateTime = WireDay(today, false),
            RequestEndDateTime = WireDay(today.AddDays(MAX_RANGE_DAYS), true),
            RequestSchedulingWindow = adminMode ? null : true,
        }, cancellationToken: ct), ct);

        var cls = response.Classes?.FirstOrDefault(c => c.Id == classId);
        if (cls is null || cls.StartDateTime is null || cls.EndDateTime is null || (!adminMode && cls.Active == false))
            throw new StudioException(404, "No such class.");
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        if (StudioReference.ToInstant(cls.EndDateTime.Value, zone) <= DateTimeOffset.UtcNow)
            throw new StudioException(409, "That class has already taken place.");
        if (IsFull(cls)) throw new StudioException(409, "The class is full.");
        return cls;
    }

    private async Task<SessionType> RequireAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        var st = (await _ref.GetSessionTypesAsync(ct)).FirstOrDefault(s => s.Id == id);
        if (st is null) throw new StudioException(404, "No such session type.");
        if (st.Type is not null && !st.Type.Is("Appointment")) throw new StudioException(400, "That is not a one-to-one session type.");
        return st;
    }

    private static bool IsFull(Class c) => c.MaxCapacity is not null && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity;

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = StudioReference.InSite(start, zone),
        EndTime = StudioReference.InSite(end, zone),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.MaxCapacity is not null && c.TotalBooked is not null ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null,
    };

    private static StudioBookingDto ToDto(StudioBooking b) => new()
    {
        BookingId = b.MindbodyId ?? 0,
        Kind = b.Kind,
        Status = b.Status == StudioBooking.CANCELLED ? "cancelled" : "booked",
        ClassId = b.ClassId,
        SessionTypeId = b.SessionTypeId,
        LocationId = b.LocationId,
        StartTime = b.StartTime,
        EndTime = b.EndTime,
    };

    /// <summary>Mindbody compares the date part only; the wall-clock fields carry the day.</summary>
    private static DateTimeOffset WireDay(DateOnly day, bool endOfDay) =>
        new(day.ToDateTime(endOfDay ? new TimeOnly(23, 59, 59) : TimeOnly.MinValue), TimeSpan.Zero);

    private static (DateOnly Start, DateOnly End) ResolveRange(string? from, string? to, DateOnly today, int defaultSpanDays)
    {
        var start = string.IsNullOrWhiteSpace(from) ? (DateOnly?)null : ParseDay(from, nameof(from));
        var end = string.IsNullOrWhiteSpace(to) ? (DateOnly?)null : ParseDay(to, nameof(to));
        if (start is null && end is null) { start = today; end = today.AddDays(defaultSpanDays); }
        else if (start is null) start = end!.Value < today ? end : today;
        else if (end is null) end = start.Value.AddDays(defaultSpanDays);
        if (start > end) throw new StudioException(400, "from must not be after to.");
        if (end.Value.DayNumber - start.Value.DayNumber > MAX_RANGE_DAYS)
            throw new StudioException(400, $"The range may cover at most {MAX_RANGE_DAYS} days.");
        return (start!.Value, end!.Value);
    }

    private static DateOnly ParseDay(string value, string name)
    {
        var v = value.Trim();
        if (DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"{name} must be a date like 2026-03-31.");
    }

    private static TimeSpan ParseTimeOfDay(string s)
    {
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var dt)) return dt.TimeOfDay;
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) return ts;
        throw new StudioException(502, "The studio returned a session time we could not read.");
    }
}
