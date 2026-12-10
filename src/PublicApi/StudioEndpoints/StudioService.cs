using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using AppointmentReq = MindbodyPublicApi.Requests.AppointmentApi;
using ClassReq = MindbodyPublicApi.Requests.ClassApi;
using ClientReq = MindbodyPublicApi.Requests.ClientApi;
using StaffReq = MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features: listing, booking, cancelling, staff views. Every Mindbody call goes through <see cref="StudioGateway"/>.</summary>
public class StudioService
{
    private const int MAX_RANGE_DAYS = 31;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly StudioGateway _gw;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, AppIdentityDbContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private string SiteId => _gw.SiteId;

    // =====================================================================
    // 1. Classes
    // =====================================================================

    public Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            var tz = await _gw.GetSiteZoneAsync(ct);
            var today = DateOnly.FromDateTime(StudioGateway.SiteNow(tz));
            var (start, end) = ResolveRange(from, to, today, defaultSpanDays: 7);

            var (raw, truncated) = await _gw.PageAllAsync<Class>(async (limit, offset) =>
            {
                var r = await _gw.CallAsync(t => _gw.Client.ClassApi.GetClasses(new ClassReq.GetClassesOperationRequest
                {
                    Authorization = t, SiteId = SiteId,
                    RequestStartDateTime = StudioGateway.ToWire(start),
                    RequestEndDateTime = StudioGateway.ToWire(end),
                    RequestHideCanceledClasses = true,
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return (r.Classes, r.PaginationResponse?.TotalResults);
            });

            var now = DateTimeOffset.UtcNow;
            var result = new ClassListResponse { Truncated = truncated };
            foreach (var c in raw.Where(IsBookableByShopper))
            {
                if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
                var s = StudioGateway.FromSiteWallClock(c.StartDateTime.Value, tz);
                var e = StudioGateway.FromSiteWallClock(c.EndDateTime.Value, tz);
                var day = DateOnly.FromDateTime(s.DateTime);
                if (s <= now || day < start || day > end) continue;
                result.Classes.Add(ToDto(c, s, e));
            }
            result.Classes = result.Classes.OrderBy(c => c.StartTime).ToList();
            return result;
        }, requestAborted);

    private static bool IsBookableByShopper(Class c)
    {
        if (c.Active == false || c.IsCanceled == true || c.IsAvailable == false) return false;
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked.Value >= c.MaxCapacity.Value) return false;
        if (c.WebCapacity.HasValue && c.WebBooked.HasValue && c.WebCapacity.Value > 0 && c.WebBooked.Value >= c.WebCapacity.Value) return false;
        return true;
    }

    private static ClassDto ToDto(Class c, DateTimeOffset s, DateTimeOffset e) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = s,
        EndTime = e,
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        TrainerName = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.MaxCapacity.HasValue && c.TotalBooked.HasValue ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null,
    };

    private static (DateOnly Start, DateOnly End) ResolveRange(string? from, string? to, DateOnly today, int defaultSpanDays)
    {
        DateOnly? f = ParseDay(from, "from");
        DateOnly? t = ParseDay(to, "to");
        DateOnly start = f ?? today;
        DateOnly end = t ?? start.AddDays(defaultSpanDays);
        if (end < start)
            throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MAX_RANGE_DAYS)
            throw new StudioException(400, $"The range may cover at most {MAX_RANGE_DAYS} days.");
        return (start, end);
    }

    private static DateOnly? ParseDay(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        // tolerate a full ISO-8601 date-time: the date part is what counts
        if (value.Length >= 10 && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
        throw new StudioException(400, $"'{name}' must be a date such as 2026-12-31.");
    }

    // =====================================================================
    // 2. Session times
    // =====================================================================

    public Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            if (sessionTypeId is null)
                throw new StudioException(400, "'sessionTypeId' is required.");
            var tz = await _gw.GetSiteZoneAsync(ct);
            var today = DateOnly.FromDateTime(StudioGateway.SiteNow(tz));
            var f = ParseDay(from, "from") ?? throw new StudioException(400, "'from' is required.");
            var t = ParseDay(to, "to") ?? throw new StudioException(400, "'to' is required.");
            if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
            if (t.DayNumber - f.DayNumber + 1 > MAX_RANGE_DAYS)
                throw new StudioException(400, $"The range may cover at most {MAX_RANGE_DAYS} days.");

            var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength
                ?? throw new StudioException(502, "The studio did not give a length for this session type.");
            var times = await GetGridAsync(sessionTypeId.Value, ct);

            var now = DateTimeOffset.UtcNow;
            var response = new SlotListResponse { SessionTypeId = sessionTypeId.Value };
            for (var day = f; day <= t; day = day.AddDays(1))
            {
                foreach (var time in times)
                {
                    var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                    var start = new DateTimeOffset(wall, tz.GetUtcOffset(wall));
                    if (start <= now) continue;
                    var endWall = wall.AddMinutes(length);
                    response.Slots.Add(new SlotDto { StartTime = start, EndTime = new DateTimeOffset(endWall, tz.GetUtcOffset(endWall)) });
                }
            }
            return response;
        }, requestAborted);

    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _gw.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(s => s.Id == sessionTypeId && (s.Type is null || s.Type == Type1.Appointment));
        return type ?? throw new StudioException(404, "That session type is not offered by the studio.");
    }

    private async Task<List<TimeSpan>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetActiveSessionTimes(new AppointmentReq.GetActiveSessionTimesOperationRequest
        {
            Authorization = t, SiteId = SiteId,
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestScheduleType = RequestScheduleType.Appointment,
        }, cancellationToken: ct), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
            ?? throw new StudioException(404, "That session type has no bookable times.");
        var times = new List<TimeSpan>();
        foreach (var s in strings)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) times.Add(ts);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) times.Add(dto.TimeOfDay);
            else throw new StudioException(502, "The studio returned a session time that could not be read.");
        }
        return times.Distinct().OrderBy(x => x).ToList();
    }

    // =====================================================================
    // Client link (created once from the eShop identity)
    // =====================================================================

    private async Task<string?> FindLinkedClientIdAsync(string userName, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
        return link is { Status: StudioClientLink.LINKED } ? link.MindbodyClientId : null;
    }

    private async Task<string> EnsureClientAsync(string userName, NewClientDetails d, CancellationToken ct)
    {
        var existing = await FindLinkedClientIdAsync(userName, ct);
        if (existing is not null) return existing;

        // The first booking carries the details every new client needs.
        await ValidateNewClientAsync(d, ct);

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(400, "Your account has no email address, which the studio needs.");

        // Claim client creation: the primary key refuses a second concurrent creator.
        var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == userName, ct);
        if (link is null)
        {
            link = new StudioClientLink { UserName = userName, Status = StudioClientLink.CREATING, CreatedUtc = DateTime.UtcNow };
            _db.StudioClientLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.Entry(link).State = EntityState.Detached;
                var winner = await WaitForLinkAsync(userName, ct);
                if (winner is not null) return winner;
                throw new StudioException(409, "Your studio profile is being created. Please try again in a moment.");
            }
        }
        else if (link.Status == StudioClientLink.LINKED)
        {
            return link.MindbodyClientId!;
        }
        else if (DateTime.UtcNow - link.CreatedUtc < StaleClaim)
        {
            var winner = await WaitForLinkAsync(userName, ct);
            if (winner is not null) return winner;
            throw new StudioException(409, "Your studio profile is being created. Please try again in a moment.");
        }
        else
        {
            link.CreatedUtc = DateTime.UtcNow; // take over a stale claim
            await _db.SaveChangesAsync(ct);
        }

        try
        {
            // A client may already exist at the studio (earlier, unknown-outcome attempt, or desk sign-up).
            var found = await FindMatchingClientAsync(email, d.FirstName!, d.LastName!, ct);
            string clientId = found ?? await CreateClientAsync(email, d, ct);
            link.Status = StudioClientLink.LINKED;
            link.MindbodyClientId = clientId;
            await _db.SaveChangesAsync(ct);
            return clientId;
        }
        catch (Exception ex) when (StudioGateway.IsUnknownOutcome(ex))
        {
            // The AddClient write may have landed: settle by looking the client up, outside the spent budget.
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var found = await FindMatchingClientAsync(email, d.FirstName!, d.LastName!, settle.Token);
                if (found is not null)
                {
                    link.Status = StudioClientLink.LINKED;
                    link.MindbodyClientId = found;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return found;
                }
                _db.StudioClientLinks.Remove(link);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception inner) when (inner is not StudioException)
            {
                _logger.LogWarning(inner, "Could not settle client creation for {User}; claim stays until stale", userName);
            }
            throw _gw.Translate(ex) ?? new StudioException(503, "The studio system is unreachable. Please try again.", ex);
        }
        catch (Exception ex) when (ex is ApiException)
        {
            // Refused: release the claim so the shopper can fix the details and try again.
            _db.StudioClientLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<string?> WaitForLinkAsync(string userName, CancellationToken ct)
    {
        for (int i = 0; i < 8; i++)
        {
            var id = await FindLinkedClientIdAsync(userName, ct);
            if (id is not null) return id;
            await Task.Delay(500, ct);
        }
        return null;
    }

    private async Task<string?> FindMatchingClientAsync(string email, string first, string last, CancellationToken ct)
    {
        var r = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientDuplicates(new ClientReq.GetClientDuplicatesOperationRequest
        {
            Authorization = t, SiteId = SiteId,
            RequestEmail = email, RequestFirstName = first, RequestLastName = last,
        }, cancellationToken: ct), ct);
        var match = r.ClientDuplicates?.FirstOrDefault(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.FirstName?.Trim(), first.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.LastName?.Trim(), last.Trim(), StringComparison.OrdinalIgnoreCase));
        return match?.Id;
    }

    private async Task<string> CreateClientAsync(string email, NewClientDetails d, CancellationToken ct)
    {
        var body = new MindbodyPublicApi.Models.AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(DateTime.SpecifyKind(d.BirthDate!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = d.Referral!.Trim(),
            HomeLocation = new Location { Id = d.HomeLocationId },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
        var r = await _gw.CallAsync(t => _gw.Client.ClientApi.AddClient(new ClientReq.AddClientOperationRequest
        {
            Authorization = t, SiteId = SiteId, Body = body,
        }, cancellationToken: ct), ct);
        var id = r.Client?.Id;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(502, "The studio did not confirm the new client.");
        return id;
    }

    private async Task ValidateNewClientAsync(NewClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need(d.FirstName, "firstName");
        Need(d.LastName, "lastName");
        Need(d.AddressLine1, "addressLine1");
        Need(d.City, "city");
        Need(d.State, "state");
        Need(d.PostalCode, "postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        Need(d.MobilePhone, "mobilePhone");
        Need(d.Referral, "referral");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");

        if (d.BirthDate!.Value.Date >= DateTime.UtcNow.Date)
            throw new StudioException(400, "'birthDate' must be in the past.");

        var locations = await _gw.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(400, "'homeLocationId' is not one of the studio locations.");

        var refs = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientReferralTypes(new ClientReq.GetClientReferralTypesOperationRequest
        {
            Authorization = t, SiteId = SiteId,
        }, cancellationToken: ct), ct);
        var canonical = refs.ReferralTypes?.FirstOrDefault(x => string.Equals(x, d.Referral!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
            throw new StudioException(400, "'referral' must be one of: " + string.Join(", ", refs.ReferralTypes ?? Array.Empty<string>()) + ".");
        d.Referral = canonical;
    }

    // =====================================================================
    // 3. Book a class
    // =====================================================================

    public Task<BookingResult> BookClassAsync(string userName, BookClassRequestBody body, CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            if (body.ClassId is null) throw new StudioException(400, "'classId' is required.");
            var classId = body.ClassId.Value;

            // The class must be one the studio offers shoppers.
            var tz = await _gw.GetSiteZoneAsync(ct);
            var cls = await FindClassAsync(classId, ct);
            if (!IsBookableByShopper(cls) || FromWall(cls.StartDateTime, tz) <= DateTimeOffset.UtcNow)
                throw new StudioException(409, "That class cannot be booked.");

            var clientId = await EnsureClientAsync(userName, body, ct);
            return await BookClassCoreAsync(userName, clientId, cls, tz, ct);
        }, requestAborted);

    public Task<BookingResult> AdminBookClassAsync(AdminBookClassRequestBody body, CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            if (string.IsNullOrWhiteSpace(body.Shopper)) throw new StudioException(400, "'shopper' is required.");
            if (body.ClassId is null) throw new StudioException(400, "'classId' is required.");

            var user = await _users.FindByNameAsync(body.Shopper.Trim()) ?? await _users.FindByEmailAsync(body.Shopper.Trim());
            if (user?.UserName is null) throw new StudioException(404, "No such shopper.");
            var clientId = await FindLinkedClientIdAsync(user.UserName, ct)
                ?? throw new StudioException(409, "That shopper is not a studio client yet; they must make their first booking themselves.");

            var tz = await _gw.GetSiteZoneAsync(ct);
            var cls = await FindClassAsync(body.ClassId.Value, ct);
            if (cls.IsCanceled == true) throw new StudioException(409, "That class is cancelled.");
            return await BookClassCoreAsync(user.UserName, clientId, cls, tz, ct);
        }, requestAborted);

    private static DateTimeOffset FromWall(DateTimeOffset? v, TimeZoneInfo tz) =>
        v is null ? DateTimeOffset.MinValue : StudioGateway.FromSiteWallClock(v.Value, tz);

    private async Task<Class> FindClassAsync(int classId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(t => _gw.Client.ClassApi.GetClasses(new ClassReq.GetClassesOperationRequest
        {
            Authorization = t, SiteId = SiteId, RequestClassIds = new[] { classId },
            // Mindbody answers only for a date window (default: today), so look across the whole booking horizon.
            RequestStartDateTime = StudioGateway.ToWireDay(DateTime.UtcNow.AddDays(-2)),
            RequestEndDateTime = StudioGateway.ToWireDay(DateTime.UtcNow.AddDays(400)),
        }, cancellationToken: ct), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, "No such class.");
    }

    private async Task<BookingResult> BookClassCoreAsync(string userName, string clientId, Class cls, TimeZoneInfo tz, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = FromWall(cls.StartDateTime, tz);
        var end = FromWall(cls.EndDateTime, tz);
        BookingResult Make(long id) => new()
        {
            BookingId = id, Kind = "class", ClassId = classId, Name = cls.ClassDescription?.Name, StartTime = start, EndTime = end,
        };

        // Claim first, then call Mindbody, then record the result.
        var (claim, won) = await ClaimAsync(userName, "class", classId.ToString(CultureInfo.InvariantCulture), ct);
        if (!won)
        {
            var settled = await AwaitExistingAsync(claim, async () =>
            {
                var visit = await FindVisitAsync(clientId, classId, start, ct);
                return visit?.Id;
            }, ct);
            if (settled is { } id) return Make(id);
            (claim, won) = await ClaimAsync(userName, "class", classId.ToString(CultureInfo.InvariantCulture), ct);
            if (!won) throw new StudioException(409, "This booking is already being processed. Please try again.");
        }

        try
        {
            var r = await _gw.CallAsync(t => _gw.Client.ClassApi.AddClientToClass(new ClassReq.AddClientToClassOperationRequest
            {
                Authorization = t, SiteId = SiteId,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
            }, cancellationToken: ct), ct);

            if (r.Visit?.WaitlistEntryId is not null)
                throw new StudioException(409, "That class is full.");
            var visitId = r.Visit?.Id ?? throw new StudioException(502, "The studio did not confirm the booking.");
            await CompleteClaimAsync(claim, visitId, Make(visitId));
            return Make(visitId);
        }
        catch (Exception ex) when (StudioGateway.IsUnknownOutcome(ex))
        {
            // The write may have landed: re-read the client's schedule outside the spent budget.
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var visit = await FindVisitAsync(clientId, classId, start, settle.Token);
                if (visit?.Id is { } found)
                {
                    await CompleteClaimAsync(claim, found, Make(found));
                    return Make(found);
                }
                await ReleaseClaimAsync(claim);
            }
            catch (Exception inner) when (inner is not StudioException)
            {
                claim.Status = StudioBookingClaim.UNKNOWN;
                await SaveQuietlyAsync();
                _logger.LogWarning(inner, "Class booking outcome for {User}/{Class} is unknown", userName, classId);
            }
            throw _gw.Translate(ex) ?? new StudioException(503, "The studio system is unreachable. Please try again.", ex);
        }
        catch (Exception ex) when (ex is ApiException || ex is StudioException)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    private async Task<VisitWithWaitlistInfo?> FindVisitAsync(string clientId, int classId, DateTimeOffset around, CancellationToken ct)
    {
        var day = around.UtcDateTime.Date;
        var visits = await ReadScheduleAsync(clientId, day.AddDays(-1), day.AddDays(2), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && !IsVisitCancelled(v));
    }

    private static bool IsVisitCancelled(VisitWithWaitlistInfo v) =>
        v.AppointmentStatus is { } s && (s.Value == "Cancelled" || s.Value == "LateCancelled");

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateTime start, DateTime end, CancellationToken ct)
    {
        var (items, truncated) = await _gw.PageAllAsync<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientSchedule(new ClientReq.GetClientScheduleOperationRequest
            {
                Authorization = t, SiteId = SiteId, RequestClientId = clientId,
                RequestStartDate = StudioGateway.ToWireDay(start), RequestEndDate = StudioGateway.ToWireDay(end),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        if (truncated)
            throw new StudioException(502, "The schedule could not be read completely.");
        return items;
    }

    // =====================================================================
    // 3b. Book a one-to-one session
    // =====================================================================

    public Task<BookingResult> BookAppointmentAsync(string userName, BookAppointmentRequestBody body, CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            if (body.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
            if (body.StartTime is null) throw new StudioException(400, "'startTime' is required (ISO-8601 with offset).");
            var tz = await _gw.GetSiteZoneAsync(ct);

            var type = await RequireAppointmentTypeAsync(body.SessionTypeId.Value, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength
                ?? throw new StudioException(502, "The studio did not give a length for this session type.");

            var startUtc = body.StartTime.Value.ToUniversalTime();
            if (startUtc <= DateTimeOffset.UtcNow) throw new StudioException(400, "That time has already passed.");
            var wall = TimeZoneInfo.ConvertTime(startUtc, tz).DateTime;
            wall = new DateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, wall.Second, DateTimeKind.Unspecified);

            var grid = await GetGridAsync(body.SessionTypeId.Value, ct);
            if (!grid.Contains(wall.TimeOfDay))
                throw new StudioException(400, "That is not a time a session of this type can start.");

            // A trainer must be free then, and that trainer is the one we book.
            var (staffId, locationId) = await FindFreeTrainerAsync(body.SessionTypeId.Value, wall, body.StaffId, length, ct);

            var clientId = await EnsureClientAsync(userName, body, ct);

            var start = new DateTimeOffset(wall, tz.GetUtcOffset(wall));
            var endWall = wall.AddMinutes(length);
            var end = new DateTimeOffset(endWall, tz.GetUtcOffset(endWall));
            BookingResult Make(long id) => new()
            {
                BookingId = id, Kind = "appointment", SessionTypeId = body.SessionTypeId, Name = type.Name, StartTime = start, EndTime = end,
            };

            var reference = $"{body.SessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmmZ}";
            var (claim, won) = await ClaimAsync(userName, "appointment", reference, ct);
            if (!won)
            {
                var settled = await AwaitExistingAsync(claim, async () =>
                    (await FindAppointmentAsync(clientId, body.SessionTypeId.Value, wall, ct))?.Id, ct);
                if (settled is { } id) return Make(id);
                (claim, won) = await ClaimAsync(userName, "appointment", reference, ct);
                if (!won) throw new StudioException(409, "This booking is already being processed. Please try again.");
            }

            try
            {
                var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.AddAppointment(new AppointmentReq.AddAppointmentOperationRequest
                {
                    Authorization = t, SiteId = SiteId,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId, LocationId = locationId, SessionTypeId = body.SessionTypeId,
                        StaffId = staffId, StartDateTime = StudioGateway.ToWire(wall), SendEmail = false,
                    },
                }, cancellationToken: ct), ct);
                var apptId = r.Appointment?.Id ?? throw new StudioException(502, "The studio did not confirm the booking.");
                await CompleteClaimAsync(claim, apptId, Make(apptId));
                return Make(apptId);
            }
            catch (Exception ex) when (StudioGateway.IsUnknownOutcome(ex))
            {
                using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    var found = await FindAppointmentAsync(clientId, body.SessionTypeId.Value, wall, settle.Token);
                    if (found?.Id is { } fid)
                    {
                        await CompleteClaimAsync(claim, fid, Make(fid));
                        return Make(fid);
                    }
                    await ReleaseClaimAsync(claim);
                }
                catch (Exception inner) when (inner is not StudioException)
                {
                    claim.Status = StudioBookingClaim.UNKNOWN;
                    await SaveQuietlyAsync();
                    _logger.LogWarning(inner, "Appointment outcome for {User}/{Ref} is unknown", userName, reference);
                }
                throw _gw.Translate(ex) ?? new StudioException(503, "The studio system is unreachable. Please try again.", ex);
            }
            catch (Exception ex) when (ex is ApiException || ex is StudioException)
            {
                await ReleaseClaimAsync(claim);
                throw;
            }
        }, requestAborted);

    private async Task<(long StaffId, int LocationId)> FindFreeTrainerAsync(int sessionTypeId, DateTime wall, long? staffId, int length, CancellationToken ct)
    {
        var day = wall.Date;
        var (items, truncated) = await _gw.PageAllAsync<Availability>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetBookableItems(new AppointmentReq.GetBookableItemsOperationRequest
            {
                Authorization = t, SiteId = SiteId,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = StudioGateway.ToWireDay(day), RequestEndDate = StudioGateway.ToWireDay(day),
                RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

        foreach (var a in items)
        {
            if (a.StartDateTime is null || a.Staff?.Id is null || a.Location?.Id is null) continue;
            // Bookable items are site-local wall-clock values.
            var aStart = a.StartDateTime.Value.DateTime;
            var aLastStart = (a.BookableEndDateTime ?? a.EndDateTime?.AddMinutes(-length))?.DateTime;
            if (aLastStart is null) continue;
            if (wall >= aStart && wall <= aLastStart.Value)
                return (a.Staff.Id.Value, a.Location.Id.Value);
        }
        if (truncated)
            throw new StudioException(502, "Trainer availability could not be read completely.");
        throw new StudioException(409, "No trainer is free at that time.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime wall, CancellationToken ct)
    {
        var list = await ReadAppointmentsAsync(clientId, wall.Date, wall.Date, ct);
        return list.FirstOrDefault(a => a.SessionTypeId == sessionTypeId
            && a.StartDateTime?.DateTime == wall
            && a.Status != Status.Cancelled && a.Status != Status.LateCancelled);
    }

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, DateTime start, DateTime end, CancellationToken ct)
    {
        var (items, truncated) = await _gw.PageAllAsync<Appointment>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetStaffAppointments(new AppointmentReq.GetStaffAppointmentsOperationRequest
            {
                Authorization = t, SiteId = SiteId, RequestClientId = clientId,
                RequestStartDate = StudioGateway.ToWireDay(start), RequestEndDate = StudioGateway.ToWireDay(end),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        if (truncated)
            throw new StudioException(502, "The appointments could not be read completely.");
        return items;
    }

    // =====================================================================
    // Booking claims (duplicate prevention)
    // =====================================================================

    private async Task<(StudioBookingClaim Claim, bool Won)> ClaimAsync(string userName, string kind, string reference, CancellationToken ct)
    {
        var existing = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.UserName == userName && c.Kind == kind && c.Reference == reference, ct);
        if (existing is null)
        {
            var claim = new StudioBookingClaim { UserName = userName, Kind = kind, Reference = reference, Status = StudioBookingClaim.PENDING };
            _db.StudioBookingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (claim, true);
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                var winner = await _db.StudioBookingClaims.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.UserName == userName && c.Kind == kind && c.Reference == reference, ct);
                if (winner is null) throw new StudioException(409, "This booking is already being processed. Please try again.");
                return (winner, false);
            }
        }

        if (existing.Status == StudioBookingClaim.CANCELLED)
        {
            // A cancelled booking can be booked again: flip it back under the concurrency token.
            existing.Status = StudioBookingClaim.PENDING;
            existing.BookingId = null;
            existing.ResultJson = null;
            existing.UpdatedUtc = DateTime.UtcNow;
            try
            {
                await _db.SaveChangesAsync(ct);
                return (existing, true);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(existing).State = EntityState.Detached;
                var winner = await _db.StudioBookingClaims.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.UserName == userName && c.Kind == kind && c.Reference == reference, ct);
                if (winner is null) throw new StudioException(409, "This booking is already being processed. Please try again.");
                return (winner, false);
            }
        }
        return (existing, false);
    }

    /// <summary>
    /// Someone else holds the claim. A complete one answers with the stored booking (a re-sent request gets the
    /// original result); a pending one is waited on briefly; an unknown or stale one is settled against Mindbody.
    /// Returns the booking id, or null when the claim was released and the caller may try again.
    /// </summary>
    private async Task<long?> AwaitExistingAsync(StudioBookingClaim seen, Func<Task<long?>> lookup, CancellationToken ct)
    {
        var current = seen;
        for (int i = 0; i < 10; i++)
        {
            if (current.Status == StudioBookingClaim.COMPLETE && current.BookingId is { } done) return done;
            if (current.Status == StudioBookingClaim.UNKNOWN
                || (current.Status == StudioBookingClaim.PENDING && DateTime.UtcNow - current.UpdatedUtc > StaleClaim))
            {
                var found = await lookup();
                var row = await _db.StudioBookingClaims.FirstOrDefaultAsync(
                    c => c.UserName == seen.UserName && c.Kind == seen.Kind && c.Reference == seen.Reference, ct);
                if (row is null) return found;
                if (found is { } id)
                {
                    row.Status = StudioBookingClaim.COMPLETE;
                    row.BookingId = id;
                    row.UpdatedUtc = DateTime.UtcNow;
                    await SaveQuietlyAsync();
                    return id;
                }
                // not at Mindbody: free the claim for a fresh attempt
                row.Status = StudioBookingClaim.CANCELLED;
                row.UpdatedUtc = DateTime.UtcNow;
                await SaveQuietlyAsync();
                return null;
            }
            await Task.Delay(1000, ct);
            var fresh = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(
                c => c.UserName == seen.UserName && c.Kind == seen.Kind && c.Reference == seen.Reference, ct);
            if (fresh is null) return null; // released by the winner (Mindbody refused)
            current = fresh;
        }
        throw new StudioException(409, "This booking is already being processed. Please try again.");
    }

    private async Task CompleteClaimAsync(StudioBookingClaim claim, long bookingId, BookingResult result)
    {
        claim.Status = StudioBookingClaim.COMPLETE;
        claim.BookingId = bookingId;
        claim.ResultJson = JsonSerializer.Serialize(result);
        claim.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseClaimAsync(StudioBookingClaim claim)
    {
        try
        {
            if (_db.Entry(claim).State == EntityState.Detached) _db.StudioBookingClaims.Attach(claim);
            _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release booking claim");
        }
    }

    private async Task SaveQuietlyAsync()
    {
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not save booking claim state"); }
    }

    // =====================================================================
    // 4. Cancel
    // =====================================================================

    public Task<CancelResult> CancelClassBookingAsync(string userName, long bookingId, CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            var done = new CancelResult { BookingId = bookingId };
            var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(
                c => c.UserName == userName && c.Kind == "class" && c.BookingId == bookingId, ct);
            if (claim?.Status == StudioBookingClaim.CANCELLED) return done; // a re-sent cancel succeeds again

            var clientId = await FindLinkedClientIdAsync(userName, ct)
                ?? throw new StudioException(404, "No such booking.");

            var visit = await FindOwnVisitAsync(clientId, bookingId, ct)
                ?? throw new StudioException(404, "No such booking.");
            if (IsVisitCancelled(visit) || visit.LateCancelled == true)
            {
                await MarkCancelledAsync(claim);
                return done;
            }
            if (visit.ClassId is null) throw new StudioException(502, "The studio did not say which class this booking is for.");

            try
            {
                await _gw.CallAsync(t => _gw.Client.ClassApi.RemoveClientFromClass(new ClassReq.RemoveClientFromClassOperationRequest
                {
                    Authorization = t, SiteId = SiteId,
                    Body = new RemoveClientFromClassRequest { ClassId = visit.ClassId.Value, ClientId = clientId, SendEmail = false },
                }, cancellationToken: ct), ct);
            }
            catch (Exception ex) when (ex is ApiException || StudioGateway.IsUnknownOutcome(ex))
            {
                // Settle: if the booking is gone, the cancel happened (this also covers a concurrent double cancel).
                using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    var again = await FindOwnVisitAsync(clientId, bookingId, settle.Token);
                    if (again is null || IsVisitCancelled(again) || again.LateCancelled == true)
                    {
                        await MarkCancelledAsync(claim);
                        return done;
                    }
                }
                catch (Exception inner) when (inner is not StudioException)
                {
                    _logger.LogWarning(inner, "Could not confirm cancellation of class booking {Booking}", bookingId);
                }
                throw;
            }

            await MarkCancelledAsync(claim);
            return done;
        }, requestAborted);

    private async Task<VisitWithWaitlistInfo?> FindOwnVisitAsync(string clientId, long bookingId, CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        var visits = await ReadScheduleAsync(clientId, today.AddDays(-2), today.AddDays(366), ct);
        return visits.FirstOrDefault(v => v.Id == bookingId && (v.ClientId is null || v.ClientId == clientId));
    }

    public Task<CancelResult> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            var done = new CancelResult { BookingId = bookingId };
            var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(
                c => c.UserName == userName && c.Kind == "appointment" && c.BookingId == bookingId, ct);
            if (claim?.Status == StudioBookingClaim.CANCELLED) return done;

            var clientId = await FindLinkedClientIdAsync(userName, ct)
                ?? throw new StudioException(404, "No such booking.");

            var appt = await FindOwnAppointmentAsync(clientId, bookingId, ct)
                ?? throw new StudioException(404, "No such booking.");
            if (appt.Status == Status.Cancelled || appt.Status == Status.LateCancelled)
            {
                await MarkCancelledAsync(claim);
                return done;
            }

            try
            {
                await _gw.CallAsync(t => _gw.Client.AppointmentApi.UpdateAppointment(new AppointmentReq.UpdateAppointmentOperationRequest
                {
                    Authorization = t, SiteId = SiteId,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, cancellationToken: ct), ct);
            }
            catch (Exception ex) when (ex is ApiException || StudioGateway.IsUnknownOutcome(ex))
            {
                using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    var again = await FindOwnAppointmentAsync(clientId, bookingId, settle.Token);
                    if (again is null || again.Status == Status.Cancelled || again.Status == Status.LateCancelled)
                    {
                        await MarkCancelledAsync(claim);
                        return done;
                    }
                }
                catch (Exception inner) when (inner is not StudioException)
                {
                    _logger.LogWarning(inner, "Could not confirm cancellation of appointment {Booking}", bookingId);
                }
                throw;
            }

            await MarkCancelledAsync(claim);
            return done;
        }, requestAborted);

    private async Task<Appointment?> FindOwnAppointmentAsync(string clientId, long bookingId, CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        var list = await ReadAppointmentsAsync(clientId, today.AddDays(-2), today.AddDays(366), ct);
        return list.FirstOrDefault(a => a.Id == bookingId && (a.ClientId is null || a.ClientId == clientId));
    }

    private async Task MarkCancelledAsync(StudioBookingClaim? claim)
    {
        if (claim is null || claim.Status == StudioBookingClaim.CANCELLED) return;
        claim.Status = StudioBookingClaim.CANCELLED;
        claim.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // a concurrent cancel already recorded it
        }
    }

    // =====================================================================
    // 5. Trainers (front desk)
    // =====================================================================

    public Task<TrainerListResponse> ListTrainersAsync(CancellationToken requestAborted) =>
        _gw.RunAsync(async ct =>
        {
            var (staff, truncated) = await _gw.PageAllAsync<Staff>(async (limit, offset) =>
            {
                var r = await _gw.CallAsync(t => _gw.Client.StaffApi.GetStaff(new StaffReq.GetStaffOperationRequest
                {
                    Authorization = t, SiteId = SiteId, RequestIncludeInactive = true,
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            });

            var trainers = staff.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();
            if (trainers.Count > 0 && trainers.All(s => string.IsNullOrWhiteSpace(s.Email) && string.IsNullOrWhiteSpace(s.MobilePhone) && string.IsNullOrWhiteSpace(s.HomePhone)))
                _logger.LogWarning("Mindbody returned no contact details for any trainer; the staff user may lack permission");

            return new TrainerListResponse
            {
                Truncated = truncated,
                Trainers = trainers.Select(s => new TrainerDto
                {
                    Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName,
                    Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                    Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode,
                    Country = s.Country, Active = s.Active, ClassTeacher = s.ClassTeacher,
                    AppointmentInstructor = s.AppointmentInstructor, Bio = s.Bio, ImageUrl = s.ImageUrl,
                }).ToList(),
            };
        }, requestAborted);
}
