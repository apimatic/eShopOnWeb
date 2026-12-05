using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features. Every Mindbody call goes through <see cref="MindbodyGateway"/>.</summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int MaxClassSpanDays = 31;
    private const int MaxSlotSpanDays = 366;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;
    private readonly StudioClaimStore _claims;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, SiteClock clock, StudioClaimStore claims, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _clock = clock;
        _claims = claims;
        _logger = logger;
    }

    /// <summary>One total budget for a request: it bounds every SDK call and every claim wait in it.</summary>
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
            throw new StudioException(504, "The studio did not answer in time.", "studio_timeout");
        }
    }

    // ===================================================================================================
    // 1. Classes
    // ===================================================================================================

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var nowSite = await _clock.NowAsync(ct);
        var start = ParseDay(from, "from") ?? nowSite.Date;
        var end = ParseDay(to, "to") ?? (from is null ? start.AddDays(7) : start);
        if (to is null && from is not null)
        {
            end = start;
        }

        if (end < start)
        {
            throw new StudioException(400, "'to' must not be before 'from'.", "invalid_range");
        }

        if ((end - start).TotalDays + 1 > MaxClassSpanDays)
        {
            throw new StudioException(400, $"The range may span at most {MaxClassSpanDays} days.", "invalid_range");
        }

        var byId = new Dictionary<int, (Class Cls, DateTimeOffset Start, DateTimeOffset End)>();
        var complete = true;
        var total = 0;
        for (var windowStart = start; windowStart <= end; windowStart = windowStart.AddDays(7))
        {
            var windowEnd = windowStart.AddDays(6) < end ? windowStart.AddDays(6) : end;
            var ws = windowStart;
            var we = windowEnd;
            var (items, ok, count) = await WalkAsync<Class>(async (limit, offset) =>
            {
                var page = await _gw.ReadAsync(token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestStartDateTime = SiteClock.DateFilter(ws),
                    RequestEndDateTime = SiteClock.DateFilter(we),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return (page.Classes, page.PaginationResponse?.TotalResults);
            });
            complete &= ok;
            total += count;

            foreach (var c in items)
            {
                if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null)
                {
                    continue;
                }

                var s = ClassTime(c.StartDateTime.Value, zone);
                var e = ClassTime(c.EndDateTime.Value, zone);
                if (s.Date < start || s.Date > end || !ShopperCanAttend(c, s, nowSite))
                {
                    continue;
                }

                byId[c.Id.Value] = (c, s, e);
            }
        }

        var list = byId.Values
            .OrderBy(v => v.Start)
            .Select(v => new StudioClassDto(
                v.Cls.Id!.Value,
                v.Cls.ClassDescription?.Name,
                v.Cls.Staff?.DisplayName ?? v.Cls.Staff?.Name,
                v.Cls.Location?.Name,
                SiteClock.Iso(v.Start),
                SiteClock.Iso(v.End),
                v.Cls.MaxCapacity is int cap && v.Cls.TotalBooked is int booked ? Math.Max(0, cap - booked) : null))
            .ToList();
        return new StudioClassListResponse(list, complete, total);
    }

    /// <summary>Class times come from the provider on the studio's wall clock.</summary>
    private static DateTimeOffset ClassTime(DateTimeOffset value, TimeZoneInfo zone) => SiteClock.FromProviderLocal(value, zone);

    private static bool ShopperCanAttend(Class c, DateTimeOffset start, DateTimeOffset nowSite)
    {
        if (c.IsCanceled == true || c.Active == false || start <= nowSite)
        {
            return false;
        }

        if (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max)
        {
            return false;
        }

        if (c.WebCapacity is int web && web > 0 && c.WebBooked is int webBooked && webBooked >= web)
        {
            return false;
        }

        return true;
    }

    // ===================================================================================================
    // 2. Session times
    // ===================================================================================================

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null)
        {
            throw new StudioException(400, "'sessionTypeId' is required.", "invalid_request");
        }

        var start = ParseDay(from, "from") ?? throw new StudioException(400, "'from' is required (yyyy-MM-dd).", "invalid_request");
        var end = ParseDay(to, "to") ?? throw new StudioException(400, "'to' is required (yyyy-MM-dd).", "invalid_request");
        if (end < start)
        {
            throw new StudioException(400, "'to' must not be before 'from'.", "invalid_range");
        }

        var days = (int)(end - start).TotalDays + 1;
        if (days > MaxSlotSpanDays)
        {
            throw new StudioException(400, $"The range may span at most {MaxSlotSpanDays} days.", "invalid_range");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var sessionType = await GetSessionTypeAsync(sessionTypeId.Value, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength!.Value);

        // The grid of start times the studio offers for the type, whether or not a trainer is free.
        var grid = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId.Value],
        }, cancellationToken: ct), ct);

        var raw = grid.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeSpan>();
        foreach (var text in raw)
        {
            if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            {
                times.Add(t.ToTimeSpan());
            }
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                times.Add(dto.DateTime.TimeOfDay);
            }
            else
            {
                throw new StudioException(502, "The studio returned a session time this server cannot read.", "studio_bad_response");
            }
        }

        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var s = SiteClock.FromWallClock(day + t, zone);
                var e = SiteClock.FromWallClock(day + t + length, zone);
                slots.Add(new StudioSlotDto(SiteClock.Iso(s), SiteClock.Iso(e)));
            }
        }

        return new StudioSlotListResponse(sessionTypeId.Value, slots, true, days);
    }

    private async Task<SessionType> GetSessionTypeAsync(int id, CancellationToken ct)
    {
        var (items, complete, _) = await WalkAsync<SessionType>(async (limit, offset) =>
        {
            var page = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (page.SessionTypes, page.PaginationResponse?.TotalResults);
        });

        var found = items.FirstOrDefault(s => s.Id == id);
        if (found is null)
        {
            if (!complete)
            {
                throw new StudioException(502, "The studio's session types could not be read in full.", "studio_incomplete");
            }

            throw new StudioException(404, "Unknown or not bookable session type.", "unknown_session_type");
        }

        if (found.Type is not null && found.Type != Type1.Appointment)
        {
            throw new StudioException(404, "Unknown or not bookable session type.", "unknown_session_type");
        }

        if (found.DefaultTimeLength is null or <= 0)
        {
            throw new StudioException(422, "The session type has no length, so it cannot be offered.", "session_type_unusable");
        }

        return found;
    }

    // ===================================================================================================
    // 3. Clients and bookings
    // ===================================================================================================

    public async Task<StudioBookingDto> BookClassAsync(string userName, int? classId, StudioRegistration? registration, bool admin, CancellationToken ct)
    {
        if (classId is null)
        {
            throw new StudioException(400, "'classId' is required.", "invalid_request");
        }

        var identityKey = StudioClaimStore.IdentityKey(userName);
        var link = await EnsureClientAsync(identityKey, registration, admin, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var nowSite = await _clock.NowAsync(ct);

        var cls = await GetClassAsync(classId.Value, ct) ?? throw new StudioException(404, "No such class.", "unknown_class");
        var start = ClassTime(cls.StartDateTime ?? throw new StudioException(502, "The studio returned a class without a start.", "studio_bad_response"), zone);
        var end = ClassTime(cls.EndDateTime ?? cls.StartDateTime!.Value, zone);
        if (admin)
        {
            if (cls.IsCanceled == true)
            {
                throw new StudioException(409, "The class is cancelled.", "class_cancelled");
            }

            if (start <= nowSite)
            {
                throw new StudioException(409, "The class has already started.", "class_started");
            }

            if (cls.MaxCapacity is int max && cls.TotalBooked is int booked && booked >= max)
            {
                throw new StudioException(409, "The class is full.", "class_full");
            }
        }
        else if (!ShopperCanAttend(cls, start, nowSite))
        {
            throw new StudioException(409, "The class is cancelled, full, over, or not open to shoppers.", "class_unavailable");
        }

        var proto = new StudioBookingClaim
        {
            ClaimKey = $"class:{link.MindbodyClientId}:{classId}",
            Kind = StudioBookingClaim.ClassKind,
            OwnerKey = identityKey,
            ProviderClientId = link.MindbodyClientId!,
            ClassId = classId,
            StartUtc = start.UtcDateTime,
            EndUtc = end.UtcDateTime,
        };
        var (claim, owner) = await _claims.ClaimAsync(proto, ct);
        if (!owner)
        {
            return ToDto(claim, zone, created: false);
        }

        string? visitId = null;
        try
        {
            var response = await _gw.WriteAsync(token => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest
                {
                    ClientId = link.MindbodyClientId!,
                    ClassId = classId.Value,
                    SendEmail = false,
                },
            }, cancellationToken: ct), ct);

            if (response.Visit?.WaitlistEntryId is not null && response.Visit.Id is null)
            {
                throw new StudioException(409, "The class is full.", "class_full");
            }

            visitId = response.Visit?.Id?.ToString(CultureInfo.InvariantCulture);
            if (visitId is null)
            {
                visitId = await FindClassVisitAsync(link.MindbodyClientId!, classId.Value, start, ct);
            }
        }
        catch (StudioOutcomeUnknownException)
        {
            // The connection failed after the studio may have booked: look the booking up before answering.
            visitId = await SettleClassBookingAsync(link.MindbodyClientId!, classId.Value, start, ct);
        }
        catch (StudioException ex) when (ex.StatusCode == 422)
        {
            // "Already booked" means what the caller wanted exists: carry on with it.
            visitId = await FindClassVisitAsync(link.MindbodyClientId!, classId.Value, start, ct);
            if (visitId is null)
            {
                await _claims.ReleaseAsync(claim);
                throw;
            }
        }
        catch
        {
            await _claims.ReleaseAsync(claim);
            throw;
        }

        if (visitId is null)
        {
            await _claims.ReleaseAsync(claim);
            throw new StudioException(502, "The studio did not confirm the booking.", "studio_bad_response");
        }

        await _claims.CompleteAsync(claim, visitId, ct);
        return ToDto(claim, zone, created: true);
    }

    private async Task<string?> SettleClassBookingAsync(string clientId, int classId, DateTimeOffset start, CancellationToken ct)
    {
        foreach (var wait in new[] { 0, 1000, 2000 })
        {
            if (wait > 0)
            {
                await Task.Delay(wait, ct);
            }

            try
            {
                var id = await FindClassVisitAsync(clientId, classId, start, ct);
                if (id is not null)
                {
                    return id;
                }
            }
            catch (StudioException ex) when (ex.StatusCode >= 500)
            {
            }
        }

        return null;
    }

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null || request.StartTime is null)
        {
            throw new StudioException(400, "'sessionTypeId' and 'startTime' are required.", "invalid_request");
        }

        var identityKey = StudioClaimStore.IdentityKey(userName);
        var link = await EnsureClientAsync(identityKey, request.Registration, allowRegistrationMissing: false, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var nowSite = await _clock.NowAsync(ct);

        var start = TimeZoneInfo.ConvertTime(request.StartTime.Value, zone);
        if (start <= nowSite)
        {
            throw new StudioException(409, "That time has already passed.", "slot_in_past");
        }

        var sessionType = await GetSessionTypeAsync(request.SessionTypeId.Value, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength!.Value);
        var wall = start.DateTime;

        // The time must be one the studio offers now with a trainer free: take trainer and location from it.
        var (availabilities, complete, _) = await WalkAsync<Availability>(async (limit, offset) =>
        {
            var page = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [request.SessionTypeId.Value],
                RequestStartDate = SiteClock.DateFilter(wall),
                RequestEndDate = SiteClock.DateFilter(wall),
                RequestIncludeResourceAvailability = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (page.Availabilities, page.PaginationResponse?.TotalResults);
        });

        var match = availabilities.FirstOrDefault(a =>
            a.StartDateTime is not null && a.EndDateTime is not null
            && a.StartDateTime.Value.DateTime <= wall
            && wall + length <= a.EndDateTime.Value.DateTime
            && (a.BookableEndDateTime is null || wall <= a.BookableEndDateTime.Value.DateTime)
            && (request.StaffId is null || a.Staff?.Id == request.StaffId));
        if (match is null)
        {
            if (!complete)
            {
                throw new StudioException(502, "The studio's availability could not be read in full.", "studio_incomplete");
            }

            throw new StudioException(409, "No trainer is free at that time.", "slot_unavailable");
        }

        if (sessionType.ResourceRequired == true)
        {
            throw new StudioException(422, "This session type needs a room or resource that cannot be chosen here.", "resource_required");
        }

        var staffId = match.Staff?.Id ?? throw new StudioException(502, "The studio returned availability without a trainer.", "studio_bad_response");
        var locationId = match.Location?.Id ?? throw new StudioException(502, "The studio returned availability without a location.", "studio_bad_response");
        var startOut = SiteClock.FromWallClock(wall, zone);
        var endOut = SiteClock.FromWallClock(wall + length, zone);

        var proto = new StudioBookingClaim
        {
            ClaimKey = $"appt:{link.MindbodyClientId}:{request.SessionTypeId}:{wall.Ticks}",
            Kind = StudioBookingClaim.AppointmentKind,
            OwnerKey = identityKey,
            ProviderClientId = link.MindbodyClientId!,
            StartUtc = startOut.UtcDateTime,
            EndUtc = endOut.UtcDateTime,
        };
        var (claim, owner) = await _claims.ClaimAsync(proto, ct);
        if (!owner)
        {
            return ToDto(claim, zone, created: false);
        }

        string? appointmentId = null;
        try
        {
            var response = await _gw.WriteAsync(token => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = link.MindbodyClientId!,
                    LocationId = locationId,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = staffId,
                    StartDateTime = SiteClock.WallAsWritten(wall),
                    ApplyPayment = false,
                    SendEmail = false,
                },
            }, cancellationToken: ct), ct);
            appointmentId = response.Appointment?.Id?.ToString(CultureInfo.InvariantCulture);
        }
        catch (StudioOutcomeUnknownException)
        {
            appointmentId = await SettleAppointmentAsync(link.MindbodyClientId!, wall, ct);
        }
        catch (StudioException ex) when (ex.StatusCode == 422)
        {
            appointmentId = await FindAppointmentAsync(link.MindbodyClientId!, wall, ct);
            if (appointmentId is null)
            {
                await _claims.ReleaseAsync(claim);
                throw;
            }
        }
        catch
        {
            await _claims.ReleaseAsync(claim);
            throw;
        }

        if (appointmentId is null)
        {
            await _claims.ReleaseAsync(claim);
            throw new StudioException(502, "The studio did not confirm the booking.", "studio_bad_response");
        }

        await _claims.CompleteAsync(claim, appointmentId, ct);
        return ToDto(claim, zone, created: true);
    }

    private async Task<string?> SettleAppointmentAsync(string clientId, DateTime wall, CancellationToken ct)
    {
        foreach (var wait in new[] { 0, 1000, 2000 })
        {
            if (wait > 0)
            {
                await Task.Delay(wait, ct);
            }

            try
            {
                var id = await FindAppointmentAsync(clientId, wall, ct);
                if (id is not null)
                {
                    return id;
                }
            }
            catch (StudioException ex) when (ex.StatusCode >= 500)
            {
            }
        }

        return null;
    }

    private static StudioBookingDto ToDto(StudioBookingClaim claim, TimeZoneInfo zone, bool created)
    {
        string Fmt(DateTime? utc) => utc is null
            ? string.Empty
            : SiteClock.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc)), zone));
        return new StudioBookingDto(claim.ProviderBookingId ?? string.Empty, claim.Kind, claim.ClassId, Fmt(claim.StartUtc), Fmt(claim.EndUtc), created);
    }

    // ---- first-booking registration ---------------------------------------------------------------------

    private async Task<StudioClientLink> EnsureClientAsync(string identityKey, StudioRegistration? registration, bool allowRegistrationMissing, CancellationToken ct)
    {
        _ = allowRegistrationMissing;
        while (true)
        {
            var link = await _claims.FindLinkAsync(identityKey, ct);
            if (link?.Status == StudioClientLink.ActiveStatus)
            {
                return link;
            }

            if (link is null)
            {
                var valid = await ValidateRegistrationAsync(registration, ct);
                var claimed = await _claims.TryClaimLinkAsync(identityKey, valid.HomeLocationId, ct);
                if (claimed is null)
                {
                    continue; // the store refused: another request is creating (or created) this shopper's client
                }

                return await CreateClientAsync(claimed, identityKey, valid, ct);
            }

            // Another request is creating the client: wait for it and carry on with its client.
            StudioClientLink? settled = null;
            try
            {
                settled = await _claims.WaitForLinkAsync(identityKey, ct);
            }
            catch (StudioException)
            {
                var stale = await _claims.TryTakeOverStaleLinkAsync(identityKey, ct);
                if (stale is null)
                {
                    throw;
                }

                var valid = await ValidateRegistrationAsync(registration, ct);
                return await CreateClientAsync(stale, identityKey, valid, ct);
            }

            if (settled?.Status == StudioClientLink.ActiveStatus)
            {
                return settled;
            }
        }
    }

    private async Task<StudioClientLink> CreateClientAsync(StudioClientLink link, string identityKey, ValidRegistration reg, CancellationToken ct)
    {
        try
        {
            var existing = await FindClientByEmailAsync(identityKey, reg.FirstName, reg.LastName, ct);
            if (existing is not null)
            {
                await _claims.ActivateLinkAsync(link, existing.Id!, existing.UniqueId, ct);
                return link;
            }

            var response = await _gw.WriteAsync(token => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = reg.FirstName,
                    LastName = reg.LastName,
                    Email = identityKey,
                    AddressLine1 = reg.AddressLine1,
                    City = reg.City,
                    State = reg.State,
                    PostalCode = reg.PostalCode,
                    BirthDate = SiteClock.DateFilter(reg.DateOfBirth),
                    MobilePhone = reg.MobilePhone,
                    ReferredBy = reg.ReferredBy,
                    HomeLocation = new Location { Id = reg.HomeLocationId },
                    SendScheduleEmails = false,
                    SendAccountEmails = false,
                    SendPromotionalEmails = false,
                },
            }, cancellationToken: ct), ct);

            if (response.Client?.Id is null)
            {
                throw new StudioException(502, "The studio did not confirm the new client.", "studio_bad_response");
            }

            await _claims.ActivateLinkAsync(link, response.Client.Id, response.Client.UniqueId, ct);
            return link;
        }
        catch (Exception ex) when (ex is StudioOutcomeUnknownException or StudioException { StatusCode: 422 })
        {
            // Unknown outcome or "already exists": the client the caller needs may be there now - look by email.
            ClientDuplicate? found = null;
            try
            {
                found = await FindClientByEmailAsync(identityKey, reg.FirstName, reg.LastName, ct);
            }
            catch (StudioException)
            {
            }

            if (found is not null)
            {
                await _claims.ActivateLinkAsync(link, found.Id!, found.UniqueId, ct);
                return link;
            }

            await _claims.ReleaseLinkAsync(link);
            throw ex is StudioOutcomeUnknownException
                ? new StudioException(503, "The studio could not confirm your profile; please try again.", "studio_outcome_unknown", ex)
                : ex;
        }
        catch
        {
            await _claims.ReleaseLinkAsync(link);
            throw;
        }
    }

    private async Task<ClientDuplicate?> FindClientByEmailAsync(string email, string firstName, string lastName, CancellationToken ct)
    {
        var response = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestEmail = email,
            RequestFirstName = firstName,
            RequestLastName = lastName,
        }, cancellationToken: ct), ct);
        return response.ClientDuplicates?.FirstOrDefault(d => string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase) && d.Id is not null);
    }

    private sealed record ValidRegistration(
        int HomeLocationId, string FirstName, string LastName, string AddressLine1, string City, string State,
        string PostalCode, DateTime DateOfBirth, string MobilePhone, string ReferredBy);

    private async Task<ValidRegistration> ValidateRegistrationAsync(StudioRegistration? r, CancellationToken ct)
    {
        if (r is null)
        {
            throw new StudioException(400,
                "This is your first studio booking: send a 'registration' with homeLocationId, firstName, lastName, addressLine1, city, state, postalCode, dateOfBirth, mobilePhone and referredBy.",
                "registration_required");
        }

        var missing = new List<string>();
        void Need(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(name);
            }
        }

        if (r.HomeLocationId is null)
        {
            missing.Add("homeLocationId");
        }

        Need(r.FirstName, "firstName");
        Need(r.LastName, "lastName");
        Need(r.AddressLine1, "addressLine1");
        Need(r.City, "city");
        Need(r.State, "state");
        Need(r.PostalCode, "postalCode");
        Need(r.DateOfBirth, "dateOfBirth");
        Need(r.MobilePhone, "mobilePhone");
        Need(r.ReferredBy, "referredBy");
        if (missing.Count > 0)
        {
            throw new StudioException(400, $"Registration is missing: {string.Join(", ", missing)}.", "registration_incomplete");
        }

        if (!DateTime.TryParseExact(r.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob >= (await _clock.NowAsync(ct)).Date)
        {
            throw new StudioException(400, "dateOfBirth must be a past date as yyyy-MM-dd.", "registration_invalid");
        }

        // The home location must be one the studio offers.
        var (locations, locComplete, _) = await WalkAsync<Location>(async (limit, offset) =>
        {
            var page = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (page.Locations, page.PaginationResponse?.TotalResults);
        });
        if (locations.All(l => l.Id != r.HomeLocationId))
        {
            throw new StudioException(locComplete ? 400 : 502,
                locComplete ? "homeLocationId is not one of the studio's locations." : "The studio's locations could not be read in full.",
                "registration_invalid");
        }

        // How they heard of the studio must be one of the studio's referral types.
        var referrals = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
        }, cancellationToken: ct), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(t => string.Equals(t, r.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
        {
            throw new StudioException(400,
                $"referredBy must be one of: {string.Join(", ", referrals.ReferralTypes ?? [])}.", "registration_invalid");
        }

        // Every field the studio requires of a client must be supplied.
        var required = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
        }, cancellationToken: ct), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation", "HomeLocationId",
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
        {
            throw new StudioException(422, $"The studio requires details this app cannot collect: {string.Join(", ", unmet)}.", "registration_unsupported");
        }

        return new ValidRegistration(r.HomeLocationId!.Value, r.FirstName!.Trim(), r.LastName!.Trim(), r.AddressLine1!.Trim(),
            r.City!.Trim(), r.State!.Trim(), r.PostalCode!.Trim(), dob, r.MobilePhone!.Trim(), referral);
    }

    // ---- reads used by the booking flows ----------------------------------------------------------------

    private async Task<Class?> GetClassAsync(int classId, CancellationToken ct)
    {
        // Class filters compare dates only and default to today: look across the whole year ahead.
        var today = (await _clock.NowAsync(ct)).Date;
        var response = await _gw.ReadAsync(token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestStartDateTime = SiteClock.DateFilter(today.AddDays(-1)),
            RequestEndDateTime = SiteClock.DateFilter(today.AddDays(365)),
            RequestClassIds = [classId],
            RequestHideCanceledClasses = false,
            RequestLimit = 10,
        }, cancellationToken: ct), ct);
        return response.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    private async Task<List<VisitWithWaitlistInfo>> ScheduleAsync(string clientId, DateTimeOffset around, CancellationToken ct)
    {
        var (visits, _, _) = await WalkAsync<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var page = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.DateFilter(around.Date.AddDays(-1)),
                RequestEndDate = SiteClock.DateFilter(around.Date.AddDays(1)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (page.Visits, page.PaginationResponse?.TotalResults);
        });
        return visits;
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true
        || v.AppointmentStatus == AppointmentStatus.Cancelled
        || v.AppointmentStatus == AppointmentStatus.LateCancelled;

    private async Task<string?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, CancellationToken ct)
    {
        var visits = await ScheduleAsync(clientId, start, ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && !IsCancelled(v));
        return visit?.Id?.ToString(CultureInfo.InvariantCulture);
    }

    private async Task<string?> FindAppointmentAsync(string clientId, DateTime wall, CancellationToken ct)
    {
        var visits = await ScheduleAsync(clientId, SiteClock.WallAsWritten(wall), ct);
        var visit = visits.FirstOrDefault(v => v.AppointmentId is > 0 && !IsCancelled(v)
                                               && v.StartDateTime is not null && v.StartDateTime.Value.DateTime == wall);
        return visit?.AppointmentId?.ToString(CultureInfo.InvariantCulture);
    }

    // ===================================================================================================
    // 4. Cancel
    // ===================================================================================================

    public async Task<StudioCancelDto> CancelBookingAsync(string userName, string kind, string bookingId, CancellationToken ct)
    {
        var identityKey = StudioClaimStore.IdentityKey(userName);
        var booking = await _claims.FindOwnedAsync(kind, bookingId, identityKey, ct)
            ?? throw new StudioException(404, "No such booking.", "unknown_booking");
        if (booking.Status == StudioBookingClaim.CancelledStatus)
        {
            return new StudioCancelDto(bookingId, "cancelled");
        }

        if (booking.Status != StudioBookingClaim.DoneStatus)
        {
            throw new StudioException(409, "This booking is still being processed.", "studio_in_progress");
        }

        var nowSite = await _clock.NowAsync(ct);
        if (booking.StartUtc is DateTime startUtc && new DateTimeOffset(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc)) <= nowSite)
        {
            throw new StudioException(409, "The booking has already started and can no longer be cancelled.", "booking_started");
        }

        var (claim, owner) = await _claims.ClaimAsync(new StudioBookingClaim
        {
            ClaimKey = $"cancel:{kind}:{bookingId}",
            Kind = "cancel",
            OwnerKey = identityKey,
            ProviderClientId = booking.ProviderClientId,
            ProviderBookingId = bookingId,
        }, ct);
        if (!owner)
        {
            return new StudioCancelDto(bookingId, "cancelled");
        }

        var startSite = booking.StartUtc is DateTime s
            ? TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)), await _clock.GetZoneAsync(ct))
            : nowSite;
        try
        {
            if (kind == StudioBookingClaim.ClassKind)
            {
                await _gw.WriteAsync(token => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = booking.ProviderClientId,
                        VisitId = int.TryParse(bookingId, out var visitId) ? visitId : null,
                        SendEmail = false,
                    },
                }, cancellationToken: ct), ct);
            }
            else
            {
                await _gw.WriteAsync(token => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest
                    {
                        AppointmentId = long.Parse(bookingId, CultureInfo.InvariantCulture),
                        Execute = "cancel",
                        SendEmail = false,
                    },
                }, cancellationToken: ct), ct);
            }
        }
        catch (StudioOutcomeUnknownException)
        {
            var gone = await SettleCancelAsync(booking, bookingId, startSite, ct);
            if (!gone)
            {
                await _claims.ReleaseAsync(claim);
                throw new StudioException(503, "The studio could not confirm the cancellation; please try again.", "studio_outcome_unknown");
            }
        }
        catch (StudioException ex) when (ex.StatusCode == 422)
        {
            // The studio may refuse a cancel that is too late or already done; if the booking is gone, it is cancelled.
            bool gone;
            try
            {
                gone = await SettleCancelAsync(booking, bookingId, startSite, ct);
            }
            catch (StudioException)
            {
                gone = false;
            }

            if (!gone)
            {
                await _claims.ReleaseAsync(claim);
                throw new StudioException(409, ex.Message, "cancel_refused", ex);
            }
        }
        catch
        {
            await _claims.ReleaseAsync(claim);
            throw;
        }

        await _claims.CompleteAsync(claim, bookingId, ct);
        await _claims.MarkCancelledAsync(booking, ct);
        return new StudioCancelDto(bookingId, "cancelled");
    }

    private async Task<bool> SettleCancelAsync(StudioBookingClaim booking, string bookingId, DateTimeOffset around, CancellationToken ct)
    {
        foreach (var wait in new[] { 0, 1000, 2000 })
        {
            if (wait > 0)
            {
                await Task.Delay(wait, ct);
            }

            try
            {
                var visits = await ScheduleAsync(booking.ProviderClientId, around, ct);
                var mine = booking.Kind == StudioBookingClaim.ClassKind
                    ? visits.Where(v => v.Id?.ToString(CultureInfo.InvariantCulture) == bookingId)
                    : visits.Where(v => v.AppointmentId?.ToString(CultureInfo.InvariantCulture) == bookingId);
                if (mine.All(IsCancelled))
                {
                    return true;
                }
            }
            catch (StudioException ex) when (ex.StatusCode >= 500)
            {
            }
        }

        return false;
    }

    // ===================================================================================================
    // 5. Trainers
    // ===================================================================================================

    public async Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var (staff, complete, total) = await WalkAsync<Staff>(async (limit, offset) =>
        {
            var page = await _gw.ReadAsync(token => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestIncludeInactive = includeInactive,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (page.StaffMembers, page.PaginationResponse?.TotalResults);
        });

        var trainers = staff
            .Where(s => !(s.ClassTeacher == false && s.AppointmentInstructor == false))
            .Select(s => new StudioTrainerDto(
                s.Id, s.Name,
                s.DisplayName ?? $"{s.FirstName} {s.LastName}".Trim(),
                s.FirstName, s.LastName, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active))
            .ToList();
        return new StudioTrainerListResponse(trainers, complete, total);
    }

    // ===================================================================================================
    // helpers
    // ===================================================================================================

    private static DateTime? ParseDay(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return day;
        }

        throw new StudioException(400, $"'{name}' must be a date as yyyy-MM-dd.", "invalid_request");
    }

    /// <summary>Walks a paged read to its end; <c>complete</c> is false when the page cap stopped it first.</summary>
    private static async Task<(List<T> Items, bool Complete, int Total)> WalkAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> readPage)
    {
        var all = new List<T>();
        var offset = 0;
        for (var pages = 0; pages < MaxPages; pages++)
        {
            var (items, total) = await readPage(PageSize, offset);
            var count = items?.Count ?? 0;
            if (items is not null)
            {
                all.AddRange(items);
            }

            offset += count;
            if (count == 0 || (total.HasValue ? offset >= total.Value : count < PageSize))
            {
                return (all, true, total ?? all.Count);
            }
        }

        return (all, false, all.Count);
    }
}
