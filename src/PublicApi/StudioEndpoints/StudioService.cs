using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features. Every method gets the request's budget token and answers 4xx through <see cref="StudioException"/>.</summary>
public class StudioService
{
    private const int PageSize = 200;
    private const int MaxPages = 15;
    private const int MaxSlots = 5000;
    private const int LookupDaysBack = 1;
    private const int LookupDaysAhead = 400;

    private readonly MindbodyAccess _mb;
    private readonly ClaimRunner _claims;
    private readonly StudioStore _store;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyAccess mb, ClaimRunner claims, StudioStore store,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _claims = claims;
        _store = store;
        _users = users;
        _logger = logger;
    }

    private string SiteId => _mb.SiteId;

    // ================================================================================================= 1. classes

    public async Task<StudioClassListResponse> ListClassesAsync(string? fromText, string? toText, CancellationToken ct)
    {
        var tz = await _mb.GetTimeZoneAsync(ct);
        var from = ParseDate(fromText, "from") ?? SiteClock.Today(tz);
        var to = ParseDate(toText, "to") ?? from.AddDays(7);
        if (to < from) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");

        var nowSite = SiteClock.ToWall(DateTimeOffset.UtcNow, tz);
        var found = new List<(Class Cls, DateTime Start)>();
        var truncated = false;
        var offset = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) { truncated = true; break; }
            var r = await _mb.RunAsync(t => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestStartDateTime = SiteClock.DateFilter(from, tz),
                RequestEndDateTime = SiteClock.DateFilter(to, tz),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.Classes ?? [];
            foreach (var c in items)
            {
                if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
                var start = c.StartDateTime.Value.DateTime;
                var d = DateOnly.FromDateTime(start);
                if (d < from || d > to) continue;
                if (start <= nowSite) continue;
                if (!Attendable(c)) continue;
                found.Add((c, start));
            }
            offset += items.Count;
            var total = r.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }

        var response = new StudioClassListResponse { From = from.ToString("yyyy-MM-dd"), To = to.ToString("yyyy-MM-dd"), Truncated = truncated };
        foreach (var (c, start) in found.OrderBy(f => f.Start).ThenBy(f => f.Cls.Id))
        {
            response.Classes.Add(new StudioClassDto
            {
                Id = c.Id!.Value,
                Name = c.ClassDescription?.Name,
                StartTime = SiteClock.Iso(start, tz),
                EndTime = SiteClock.Iso(c.EndDateTime!.Value.DateTime, tz),
                LocationId = c.Location?.Id,
                LocationName = c.Location?.Name,
                Instructor = c.Staff?.DisplayName ?? c.Staff?.Name,
                SpotsLeft = c.MaxCapacity is { } cap ? Math.Max(0, cap - (c.TotalBooked ?? 0)) : null,
            });
        }
        if (truncated && response.Classes.Count > 0)
            response.NextFrom = DateOnly.FromDateTime(found.Max(f => f.Start)).ToString("yyyy-MM-dd");
        return response;
    }

    private static bool Attendable(Class c) =>
        c.IsCanceled != true && c.Active != false && c.IsAvailable != false && !IsFull(c);

    private static bool IsFull(Class c) =>
        (c.MaxCapacity is { } cap && c.TotalBooked is { } booked && booked >= cap)
        || (c.WebCapacity is { } wcap && wcap > 0 && c.WebBooked is { } wbooked && wbooked >= wcap);

    // ================================================================================================= 2. session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(string? sessionTypeText, string? fromText, string? toText, CancellationToken ct)
    {
        if (!int.TryParse(sessionTypeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sessionTypeId))
            throw new StudioException(400, "invalid_session_type", "sessionTypeId is required and must be a number.");
        var from = ParseDate(fromText, "from") ?? throw new StudioException(400, "missing_from", "'from' is required (yyyy-MM-dd).");
        var to = ParseDate(toText, "to") ?? throw new StudioException(400, "missing_to", "'to' is required (yyyy-MM-dd).");
        if (to < from) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");

        var tz = await _mb.GetTimeZoneAsync(ct);
        var sessionType = await GetAppointmentSessionType(sessionTypeId, ct);

        var times = new SortedSet<TimeOnly>();
        var r = await _mb.RunAsync(t => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: ct), ct);
        foreach (var group in r.SessionTypeActiveSessionTimes ?? [])
        {
            if (group.SessionTypeId != sessionTypeId) continue;
            foreach (var text in group.ActiveSessionTimes ?? [])
            {
                if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod)) times.Add(tod);
                else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) times.Add(TimeOnly.FromDateTime(dto.DateTime));
                else _logger.LogWarning("Unreadable active session time {Value}", text);
            }
        }

        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        var response = new StudioSlotListResponse
        {
            SessionTypeId = sessionTypeId,
            SessionTypeName = sessionType.Name,
            From = from.ToString("yyyy-MM-dd"),
            To = to.ToString("yyyy-MM-dd"),
        };
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var wall = day.ToDateTime(tod);
                if (tz.IsInvalidTime(wall)) continue; // does not exist on the day the clocks go forward
                if (response.Slots.Count >= MaxSlots)
                {
                    response.Truncated = true;
                    response.NextFrom = day.ToString("yyyy-MM-dd");
                    return response;
                }
                var start = SiteClock.FromWall(wall, tz);
                var end = SiteClock.FromWall(wall + length, tz);
                response.Slots.Add(new StudioSlotDto { StartTime = SiteClock.Iso(start), EndTime = SiteClock.Iso(end) });
            }
        }
        return response;
    }

    private async Task<SessionType> GetAppointmentSessionType(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        var st = types.FirstOrDefault(s => s.Id == sessionTypeId && s.Type is { } ty && ty.Is("Appointment"));
        if (st is null)
            throw new StudioException(404, "unknown_session_type", $"There is no bookable session type {sessionTypeId}.");
        return st;
    }

    // ================================================================================================= 5. trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var response = new StudioTrainerListResponse();
        var offset = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) { response.Truncated = true; break; }
            var r = await _mb.RunAsync(t => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestIncludeInactive = includeInactive,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.StaffMembers ?? [];
            foreach (var s in items)
            {
                if (s.Id is null or < 0) continue; // the studio's built-in system accounts are not trainers
                response.Trainers.Add(new StudioTrainerDto
                {
                    Id = s.Id.Value,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    Name = s.Name,
                    DisplayName = s.DisplayName,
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
                    Active = s.Active,
                    IsAppointmentInstructor = s.AppointmentInstructor,
                    IsClassTeacher = s.ClassTeacher,
                });
            }
            offset += items.Count;
            var total = r.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }
        response.Total = response.Trainers.Count;
        return response;
    }

    // ================================================================================================= client (find-or-create)

    private async Task<(string? Email, string UserName)> IdentityAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        return (user?.Email, userName);
    }

    private async Task<StudioClientRef> EnsureClientAsync(string userName, string? email, StudioProfile? supplied, CancellationToken ct)
    {
        var existing = await _store.GetAsync(StudioClaim.KindClient, userName);
        if (existing is { State: StudioClaim.Done, ResultJson: not null })
            return System.Text.Json.JsonSerializer.Deserialize<StudioClientRef>(existing.ResultJson)!;

        var profile = supplied ?? new StudioProfile();
        var missing = profile.Missing();
        if (profile.InvalidBirthDate is not null)
            throw new StudioException(400, "invalid_date_of_birth", "dateOfBirth must be a date such as 1990-04-25.");
        if (missing.Count > 0)
            throw new StudioException(400, "client_details_required",
                "A first booking needs the details the studio asks of every new client. Missing: " + string.Join(", ", missing) + ".");
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(400, "email_required", "The signed-in account has no email address, which the studio needs.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == profile.HomeLocationId))
            throw new StudioException(400, "unknown_home_location", $"There is no studio location {profile.HomeLocationId}.");
        var referrals = await _mb.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, profile.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "unknown_referral", "referredBy must be one of: " + string.Join(", ", referrals) + ".");

        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(profile.FirstName) ? local : profile.FirstName!.Trim();
        var last = string.IsNullOrWhiteSpace(profile.LastName) ? "eShopOnWeb" : profile.LastName!.Trim();

        return await _claims.RunAsync(
            StudioClaim.KindClient, userName, userName,
            perform: async c =>
            {
                var dup = await FindClientAsync(first, last, email, c);
                if (dup is not null) return dup;
                try
                {
                    var r = await _mb.RunAsync(t => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = t,
                        Body = new AddClientRequest
                        {
                            FirstName = first,
                            LastName = last,
                            Email = email,
                            AddressLine1 = profile.StreetAddress!.Trim(),
                            City = profile.City!.Trim(),
                            State = profile.State!.Trim(),
                            PostalCode = profile.PostalCode!.Trim(),
                            MobilePhone = profile.MobilePhone!.Trim(),
                            ReferredBy = referral,
                            BirthDate = new DateTimeOffset(profile.DateOfBirth!.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero) /* noon UTC: the same calendar day in every studio zone from the Americas to Europe */,
                            HomeLocation = new Location { Id = profile.HomeLocationId },
                            ReactivateInactiveClient = true,
                            SendAccountEmails = false,
                            SendScheduleEmails = false,
                            SendPromotionalEmails = false,
                        },
                    }, cancellationToken: c), c);
                    if (r.Client?.Id is null)
                        throw new StudioException(503, "studio_unavailable", "The studio did not confirm the new client.");
                    return new StudioClientRef { Id = r.Client.Id, UniqueId = r.Client.UniqueId };
                }
                catch (StudioException se)
                {
                    // The create lost a race (or the client exists): what the caller wanted exists, so use it.
                    // The same re-read settles a create whose answer never arrived.
                    var winner = await TryAsync(() => FindClientAsync(first, last, email, c));
                    if (winner is not null) return winner;
                    throw se.MayHaveLanded ? new StudioException(503, "studio_unavailable", "The studio could not be reached; please try again.", se) : se;
                }
            },
            reconcile: c => FindClientAsync(first, last, email, c),
            bookingIdOf: _ => null,
            checkRecordedResult: false,
            ct);
    }

    private async Task<StudioClientRef?> FindClientAsync(string first, string last, string email, CancellationToken ct)
    {
        var r = await _mb.RunAsync(t => _mb.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestFirstName = first,
            RequestLastName = last,
            RequestEmail = email,
        }, cancellationToken: ct), ct);
        var d = r.ClientDuplicates?.FirstOrDefault(x => x.Id is not null);
        return d is null ? null : new StudioClientRef { Id = d.Id!, UniqueId = d.UniqueId };
    }

    private static async Task<T?> TryAsync<T>(Func<Task<T?>> f) where T : class
    {
        try { return await f(); } catch (Exception) { return null; }
    }

    private async Task<StudioClientRef?> ExistingClientAsync(string userName)
    {
        var row = await _store.GetAsync(StudioClaim.KindClient, userName);
        return row is { State: StudioClaim.Done, ResultJson: not null }
            ? System.Text.Json.JsonSerializer.Deserialize<StudioClientRef>(row.ResultJson)
            : null;
    }

    // ================================================================================================= 3/6. book a class

    public async Task<StudioBookingResult> BookClassAsync(string userName, int classId, StudioProfile? profile, bool byStaff, CancellationToken ct)
    {
        var tz = await _mb.GetTimeZoneAsync(ct);
        var (email, _) = await IdentityAsync(userName);
        var cls = await FindClassAsync(classId, ct)
            ?? throw new StudioException(404, "class_not_found", $"There is no class {classId} in the timetable.");

        var start = cls.StartDateTime!.Value.DateTime;
        if (cls.IsCanceled == true) throw new StudioException(409, "class_cancelled", "This class has been cancelled.");
        if (start <= SiteClock.ToWall(DateTimeOffset.UtcNow, tz)) throw new StudioException(409, "class_started", "This class has already started.");
        if (IsFull(cls)) throw new StudioException(409, "class_full", "This class is full.");
        if (!byStaff && (cls.Active == false || cls.IsAvailable == false))
            throw new StudioException(409, "class_not_bookable", "This class is not open for booking.");

        var key = $"{userName.ToLowerInvariant()}|class:{classId}";
        StudioBookingResult Result(Visit? v) => new()
        {
            BookingId = v?.Id ?? 0,
            Type = "class",
            ClassId = classId,
            LocationId = cls.Location?.Id,
            StaffId = cls.Staff?.Id,
            StartTime = SiteClock.Iso(cls.StartDateTime!.Value.DateTime, tz),
            EndTime = SiteClock.Iso(cls.EndDateTime!.Value.DateTime, tz),
        };

        return await _claims.RunAsync(
            StudioClaim.KindClassBooking, key, userName,
            perform: async c =>
            {
                var client = await EnsureClientAsync(userName, email, profile, c);
                try
                {
                    var r = await _mb.RunAsync(t => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = t,
                        Body = new AddClientToClassRequest
                        {
                            ClientId = client.Id,
                            ClassId = classId,
                            RequirePayment = false,
                            SendEmail = false,
                            BookAsDropIn = true,
                        },
                    }, cancellationToken: c), c);
                    var visit = r.Visit;
                    if (visit?.Id is null)
                        throw new StudioException(503, "studio_unavailable", "The studio did not confirm the booking.");
                    return Result(new Visit { Id = visit.Id });
                }
                catch (StudioException se) when (se.MayHaveLanded || se.StatusCode is 409 or 422)
                {
                    // Settle from Mindbody: a refused repeat (already booked) or an answer that never arrived.
                    var visit = await TryAsync(() => FindClassVisitAsync(client.Id, cls, tz, CancellationToken.None));
                    if (visit is not null) return Result(visit);
                    if (se.MayHaveLanded)
                        throw new UnknownOutcomeException("The booking may have been made; it is being checked. Please retry shortly.", se);
                    throw;
                }
            },
            reconcile: async c =>
            {
                var client = await ExistingClientAsync(userName);
                if (client is null) return null;
                var visit = await FindClassVisitAsync(client.Id, cls, tz, c);
                return visit is null ? null : Result(visit);
            },
            bookingIdOf: r => r.BookingId,
            checkRecordedResult: true,
            ct);
    }

    private async Task<Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var tz = await _mb.GetTimeZoneAsync(ct);
        var today = SiteClock.Today(tz);
        var r = await _mb.RunAsync(t => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClassIds = [classId],
            RequestStartDateTime = SiteClock.DateFilter(today.AddDays(-LookupDaysBack), tz),
            RequestEndDateTime = SiteClock.DateFilter(today.AddDays(LookupDaysAhead), tz),
        }, cancellationToken: ct), ct);
        var c = r.Classes?.FirstOrDefault(x => x.Id == classId);
        return c?.StartDateTime is null || c.EndDateTime is null ? null : c;
    }

    private async Task<List<Visit>> ClientVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var tz = await _mb.GetTimeZoneAsync(ct);
        var all = new List<Visit>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var r = await _mb.RunAsync(t => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.DateFilter(from, tz),
                RequestEndDate = SiteClock.DateFilter(to, tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.Visits ?? [];
            all.AddRange(items);
            offset += items.Count;
            var total = r.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }
        return all;
    }

    private static bool IsCancelled(Visit v) =>
        v.LateCancelled == true || (v.AppointmentStatus is { } s && (s.Is("Cancelled") || s.Is("LateCancelled")));

    private async Task<Visit?> FindClassVisitAsync(string clientId, Class cls, TimeZoneInfo tz, CancellationToken ct)
    {
        var d = DateOnly.FromDateTime(cls.StartDateTime!.Value.DateTime);
        var visits = await ClientVisitsAsync(clientId, d.AddDays(-1), d.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == cls.Id && v.Id is not null && !IsCancelled(v));
    }

    // ================================================================================================= 6. book for a shopper

    public async Task<StudioBookingResult> BookClassForShopperAsync(string shopper, int classId, StudioProfile? profile, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        if (user?.UserName is null)
            throw new StudioException(404, "shopper_not_found", $"There is no shopper '{shopper}'.");
        return await BookClassAsync(user.UserName, classId, profile, byStaff: true, ct);
    }

    // ================================================================================================= 3. book an appointment

    public async Task<StudioBookingResult> BookAppointmentAsync(string userName, int sessionTypeId, long staffId, int locationId,
        string startText, StudioProfile? profile, CancellationToken ct)
    {
        var tz = await _mb.GetTimeZoneAsync(ct);
        var (email, _) = await IdentityAsync(userName);
        var sessionType = await GetAppointmentSessionType(sessionTypeId, ct);
        if (sessionType.ResourceRequired == true)
            throw new StudioException(409, "resource_required", "This session type needs a resource and cannot be booked online.");

        if (!DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var requested))
            throw new StudioException(400, "invalid_start_time", "startTime must be an ISO-8601 date-time with its UTC offset.");
        // A start without an offset is read as the studio's own clock.
        var hasOffset = System.Text.RegularExpressions.Regex.IsMatch(startText.Trim(), @"(Z|[+-]\d{2}:?\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var wall = hasOffset ? SiteClock.ToWall(requested, tz) : requested.DateTime;
        var startOffset = SiteClock.FromWall(wall, tz);
        if (startOffset <= DateTimeOffset.UtcNow)
            throw new StudioException(409, "slot_in_past", "That time has already passed.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == locationId))
            throw new StudioException(400, "unknown_location", $"There is no studio location {locationId}.");

        var day = DateOnly.FromDateTime(wall);
        var availability = await FindAvailabilityAsync(sessionTypeId, staffId, locationId, wall, ct);
        if (availability is null)
            throw new StudioException(409, "slot_unavailable", "That trainer is not available for that session at that time.");

        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        var key = $"{userName.ToLowerInvariant()}|appt:{sessionTypeId}:{staffId}:{locationId}:{startOffset.UtcTicks}";
        StudioBookingResult Result(long id) => new()
        {
            BookingId = id,
            Type = "appointment",
            SessionTypeId = sessionTypeId,
            StaffId = staffId,
            LocationId = locationId,
            StartTime = SiteClock.Iso(startOffset),
            EndTime = SiteClock.Iso(SiteClock.FromWall(wall + length, tz)),
        };

        return await _claims.RunAsync(
            StudioClaim.KindAppointmentBooking, key, userName,
            perform: async c =>
            {
                var client = await EnsureClientAsync(userName, email, profile, c);
                try
                {
                    var r = await _mb.RunAsync(t => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = t,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = client.Id,
                            LocationId = locationId,
                            SessionTypeId = sessionTypeId,
                            StaffId = staffId,
                            StartDateTime = AppointmentWire(wall),
                            ApplyPayment = false,
                            SendEmail = false,
                        },
                    }, cancellationToken: c), c);
                    if (r.Appointment?.Id is null)
                        throw new StudioException(503, "studio_unavailable", "The studio did not confirm the booking.");
                    return Result(r.Appointment.Id.Value);
                }
                catch (StudioException se) when (se.MayHaveLanded || se.StatusCode is 409 or 422)
                {
                    var found = await TryAsync(() => FindAppointmentAsync(client.Id, staffId, wall, CancellationToken.None));
                    if (found?.Id is not null) return Result(found.Id.Value);
                    if (se.MayHaveLanded)
                        throw new UnknownOutcomeException("The booking may have been made; it is being checked. Please retry shortly.", se);
                    throw;
                }
            },
            reconcile: async c =>
            {
                var client = await ExistingClientAsync(userName);
                if (client is null) return null;
                var found = await FindAppointmentAsync(client.Id, staffId, wall, c);
                return found?.Id is null ? null : Result(found.Id.Value);
            },
            bookingIdOf: r => r.BookingId,
            checkRecordedResult: true,
            ct);
    }

    /// <summary>
    /// Mindbody reads an appointment's start as the studio's wall clock and ignores the offset (checked against the
    /// sandbox with Test = true: 10:30Z was accepted for a trainer free from 10:30 studio time, 18:30Z was refused),
    /// and the SDK writes UTC, so the wall clock is written as if it were UTC.
    /// </summary>
    private static DateTimeOffset AppointmentWire(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, long staffId, int locationId, DateTime wall, CancellationToken ct)
    {
        var tz = await _mb.GetTimeZoneAsync(ct);
        var day = DateOnly.FromDateTime(wall);
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var r = await _mb.RunAsync(t => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStaffIds = [staffId],
                RequestLocationIds = [locationId],
                RequestStartDate = SiteClock.DateFilter(day, tz),
                RequestEndDate = SiteClock.DateFilter(day, tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.Availabilities ?? [];
            var hit = items.FirstOrDefault(a =>
                a.Staff?.Id == staffId && a.Location?.Id == locationId
                && a.StartDateTime is { } s && a.BookableEndDateTime is { } e
                && s.DateTime <= wall && wall <= e.DateTime);
            if (hit is not null) return hit;
            offset += items.Count;
            var total = r.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }
        return null;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, long staffId, DateTime wall, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var list = await ClientAppointmentsAsync(clientId, day, day, null, ct);
        return list.FirstOrDefault(a => a.StaffId == staffId && a.StartDateTime is { } s && s.DateTime == wall && !AppointmentCancelled(a));
    }

    private async Task<List<Appointment>> ClientAppointmentsAsync(string clientId, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var tz = await _mb.GetTimeZoneAsync(ct);
        var all = new List<Appointment>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var r = await _mb.RunAsync(t => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = SiteClock.DateFilter(from, tz),
                RequestEndDate = SiteClock.DateFilter(to, tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var items = r.Appointments ?? [];
            all.AddRange(items);
            offset += items.Count;
            var total = r.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }
        return all;
    }

    private static bool AppointmentCancelled(Appointment a) =>
        a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled"));

    // ================================================================================================= 4. cancel

    public async Task<StudioCancelResult> CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var key = bookingId.ToString(CultureInfo.InvariantCulture);
        await EnsureNotSomeoneElsesAsync(StudioClaim.KindClassCancel, key, userName);
        var client = await ExistingClientAsync(userName)
            ?? throw new StudioException(404, "booking_not_found", "No such booking for this account.");
        var tz = await _mb.GetTimeZoneAsync(ct);

        async Task<Visit?> OwnVisit(CancellationToken c)
        {
            var today = SiteClock.Today(tz);
            var visits = await ClientVisitsAsync(client.Id, today.AddDays(-LookupDaysBack), today.AddDays(LookupDaysAhead), c);
            return visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null);
        }

        return await _claims.RunAsync(
            StudioClaim.KindClassCancel, key, userName,
            perform: async c =>
            {
                var visit = await OwnVisit(c);
                if (visit is null || IsCancelled(visit))
                    throw new StudioException(404, "booking_not_found", "No such booking for this account.");

                var cls = await FindClassAsync(visit.ClassId!.Value, c);
                var late = await IsLateAsync(cls?.ClassDescription?.Program?.Id, visit.StartDateTime!.Value.DateTime, tz, c);
                try
                {
                    await _mb.RunAsync(t => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = t,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = visit.ClassId.Value,
                            ClientId = client.Id,
                            VisitId = (int)bookingId,
                            LateCancel = late,
                            SendEmail = false,
                        },
                    }, cancellationToken: c), c);
                }
                catch (StudioException se) when (se.MayHaveLanded)
                {
                    // Settle from Mindbody: only a clear "it is gone" counts as done.
                    var gone = false;
                    try { var after = await OwnVisit(CancellationToken.None); gone = after is null || IsCancelled(after); } catch (Exception) { }
                    if (!gone)
                        throw new UnknownOutcomeException("The cancellation may have been made; it is being checked. Please retry shortly.", se);
                }
                await _store.DeleteByBookingIdAsync(StudioClaim.KindClassBooking, bookingId);
                return new StudioCancelResult { BookingId = bookingId, Type = "class", LateCancelled = late };
            },
            reconcile: async c =>
            {
                var visit = await OwnVisit(c);
                return visit is null || IsCancelled(visit)
                    ? new StudioCancelResult { BookingId = bookingId, Type = "class", LateCancelled = visit?.LateCancelled == true }
                    : null;
            },
            bookingIdOf: _ => null,
            checkRecordedResult: false,
            ct);
    }

    public async Task<StudioCancelResult> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var key = bookingId.ToString(CultureInfo.InvariantCulture);
        await EnsureNotSomeoneElsesAsync(StudioClaim.KindAppointmentCancel, key, userName);
        var client = await ExistingClientAsync(userName)
            ?? throw new StudioException(404, "booking_not_found", "No such booking for this account.");
        var tz = await _mb.GetTimeZoneAsync(ct);
        if (bookingId is < 1 or > int.MaxValue)
            throw new StudioException(404, "booking_not_found", "No such booking for this account.");

        async Task<Appointment?> Own(CancellationToken c)
        {
            var today = SiteClock.Today(tz);
            var list = await ClientAppointmentsAsync(client.Id, today.AddDays(-LookupDaysBack), today.AddDays(LookupDaysAhead), [(int)bookingId], c);
            return list.FirstOrDefault(a => a.Id == bookingId && a.ClientId == client.Id);
        }

        return await _claims.RunAsync(
            StudioClaim.KindAppointmentCancel, key, userName,
            perform: async c =>
            {
                var appt = await Own(c);
                if (appt is null || AppointmentCancelled(appt))
                    throw new StudioException(404, "booking_not_found", "No such booking for this account.");

                var types = await _mb.GetSessionTypesAsync(c);
                var programId = types.FirstOrDefault(s => s.Id == appt.SessionTypeId)?.ProgramId;
                var late = await IsLateAsync(programId, appt.StartDateTime!.Value.DateTime, tz, c);
                Task Update(string execute) => _mb.RunAsync(t => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = execute, SendEmail = false },
                }, cancellationToken: c), c);
                try
                {
                    try
                    {
                        await Update(late ? "latecancel" : "cancel");
                    }
                    catch (StudioException se) when (late && !se.MayHaveLanded && se.StatusCode is 409 or 422)
                    {
                        // Mindbody can only record a late cancellation for an appointment that has a visit; otherwise a plain cancel.
                        late = false;
                        await Update("cancel");
                    }
                }
                catch (StudioException se) when (se.MayHaveLanded)
                {
                    // A 2xx whose body does not match the SDK's model also lands here (the studio's update answer drifts):
                    // settle from Mindbody, where a cancelled appointment is no longer listed.
                    var gone = false;
                    try { var after = await Own(CancellationToken.None); gone = after is null || AppointmentCancelled(after); } catch (Exception) { }
                    if (!gone)
                        throw new UnknownOutcomeException("The cancellation may have been made; it is being checked. Please retry shortly.", se);
                }
                await _store.DeleteByBookingIdAsync(StudioClaim.KindAppointmentBooking, bookingId);
                return new StudioCancelResult { BookingId = bookingId, Type = "appointment", LateCancelled = late };
            },
            reconcile: async c =>
            {
                var appt = await Own(c);
                return appt is null || AppointmentCancelled(appt)
                    ? new StudioCancelResult { BookingId = bookingId, Type = "appointment" }
                    : null;
            },
            bookingIdOf: _ => null,
            checkRecordedResult: false,
            ct);
    }

    /// <summary>A booking that belongs to someone else is "not found", never "forbidden", so ids are not disclosed.</summary>
    private async Task EnsureNotSomeoneElsesAsync(string kind, string key, string userName)
    {
        var row = await _store.GetAsync(kind, key);
        if (row is not null && !string.Equals(row.UserName, userName, StringComparison.OrdinalIgnoreCase))
            throw new StudioException(404, "booking_not_found", "No such booking for this account.");
    }

    /// <summary>Inside the program's late-cancel window (CancelOffset, in minutes) a cancellation is recorded as late.</summary>
    private async Task<bool> IsLateAsync(int? programId, DateTime startWall, TimeZoneInfo tz, CancellationToken ct)
    {
        if (programId is null) return false;
        var programs = await _mb.GetProgramsAsync(ct);
        var minutes = programs.FirstOrDefault(p => p.Id == programId)?.CancelOffset ?? 0;
        if (minutes <= 0) return false;
        var now = SiteClock.ToWall(DateTimeOffset.UtcNow, tz);
        return startWall - now < TimeSpan.FromMinutes(minutes);
    }

    // ================================================================================================= helpers

    private static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, "invalid_date", $"'{name}' must be a date such as 2026-12-31.");
    }
}
