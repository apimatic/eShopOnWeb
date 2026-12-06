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
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio bookings: the business rules on top of <see cref="MindbodyGateway"/> and the app's own
/// records (<see cref="StudioClient"/>, <see cref="StudioBooking"/>).
/// Every public method runs inside the overall request budget.
/// </summary>
public class StudioService
{
    private const int MaxRangeDays = 31;
    private const int MaxPages = 20;
    private const int PageSize = 100;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _mb;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, MindbodyGateway mb, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _db = db;
        _mb = mb;
        _users = users;
        _logger = logger;
    }

    // ===================================================================================
    // 1. Classes
    // ===================================================================================

    public Task<ListStudioClassesResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            var tz = await _mb.GetSiteTimeZoneAsync(ct);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
            var start = from ?? today;
            var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
            if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber > MaxRangeDays) throw new StudioException(400, $"The range must not be longer than {MaxRangeDays} days.");

            var (classes, truncated) = await FetchClassesAsync(start, end, null, hideCanceled: true, tz, ct);
            var now = DateTimeOffset.UtcNow;
            var response = new ListStudioClassesResponse
            {
                Truncated = truncated,
                Classes = classes
                    .Select(c => (Class: c, Dto: ToDto(c, tz)))
                    .Where(x => IsAttendable(x.Class, x.Dto, now))
                    .Select(x => x.Dto)
                    .OrderBy(d => d.StartTime)
                    .ToList(),
            };
            return response;
        });

    private async Task<(List<Class> Classes, bool Truncated)> FetchClassesAsync(
        DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, bool hideCanceled, TimeZoneInfo tz, CancellationToken ct)
    {
        var all = new List<Class>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _mb.Call((tok, t) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestStartDateTime = MindbodyGateway.DateOnlyForQuery(from),
                RequestEndDateTime = MindbodyGateway.DateOnlyForQuery(to),
                RequestHideCanceledClasses = hideCanceled,
                RequestClassIds = classIds,
                RequestLimit = PageSize,
                RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.Classes ?? [];
            all.AddRange(items);
            offset += items.Count;
            var total = r.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) return (all, false);
            if (total is null && items.Count < PageSize) return (all, false);
        }
        _logger.LogWarning("Class listing cut short after {Pages} pages", MaxPages);
        return (all, true);
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo tz)
    {
        var start = c.StartDateTime is { } s ? MindbodyGateway.FromSiteWallClock(s, tz) : default;
        var end = c.EndDateTime is { } e ? MindbodyGateway.FromSiteWallClock(e, tz) : default;
        var staff = c.Staff;
        var trainer = !string.IsNullOrWhiteSpace(staff?.DisplayName) ? staff!.DisplayName
            : !string.IsNullOrWhiteSpace(staff?.Name) ? staff!.Name
            : string.Join(' ', new[] { staff?.FirstName, staff?.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return new StudioClassDto
        {
            Id = c.Id ?? 0,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = start,
            EndTime = end,
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            TrainerName = string.IsNullOrWhiteSpace(trainer) ? null : trainer,
        };
    }

    /// <summary>A class a shopper can attend: on the timetable, not canceled, open for online sign-up, with room, not yet started.</summary>
    private static bool IsAttendable(Class c, StudioClassDto dto, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (c.IsAvailable == false) return false;
        if (c.WebCapacity is { } cap && (cap <= 0 || (c.WebBooked ?? 0) >= cap)) return false;
        return dto.StartTime > now;
    }

    // ===================================================================================
    // 2. Session times
    // ===================================================================================

    public Task<ListSessionSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber > MaxRangeDays) throw new StudioException(400, $"The range must not be longer than {MaxRangeDays} days.");

            var tz = await _mb.GetSiteTimeZoneAsync(ct);
            var type = await RequireSessionTypeAsync(sessionTypeId, ct);
            var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (minutes is null or <= 0) throw new StudioException(422, "This session type has no fixed length, so no times can be listed for it.");

            var starts = await GetStartTimesOfDayAsync(sessionTypeId, ct);
            var slots = new List<SessionSlotDto>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var tod in starts)
                {
                    var wall = day.ToDateTime(TimeOnly.FromTimeSpan(tod));
                    if (tz.IsInvalidTime(wall)) continue;
                    var start = MindbodyGateway.FromSiteWallClock(wall, tz);
                    slots.Add(new SessionSlotDto { StartTime = start, EndTime = start.AddMinutes(minutes.Value) });
                }
            }
            return new ListSessionSlotsResponse { SessionTypeId = sessionTypeId, Slots = slots };
        });

    private async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        return types.FirstOrDefault(t => t.Id == sessionTypeId)
            ?? throw new StudioException(404, "Unknown session type.");
    }

    private async Task<List<TimeSpan>> GetStartTimesOfDayAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.Call((tok, t) => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: t), ct);

        var raw = r.SessionTypeActiveSessionTimes?
            .Where(x => x.SessionTypeId == sessionTypeId)
            .SelectMany(x => x.ActiveSessionTimes ?? [])
            ?? [];
        var result = new SortedSet<TimeSpan>();
        foreach (var text in raw)
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                result.Add(ts);
            else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                result.Add(dt.TimeOfDay);
            else
                _logger.LogWarning("Ignoring an unreadable session time");
        }
        return result.ToList();
    }

    // ===================================================================================
    // 3. Book
    // ===================================================================================

    public Task<StudioBookingResponse> BookClassAsync(string buyer, BookClassRequest request, CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            if (request.ClassId <= 0) throw new StudioException(400, "classId is required.");
            var tz = await _mb.GetSiteTimeZoneAsync(ct);

            // A repeated request (the app resends when it hears nothing) gets the stored success.
            var existing = await LoadBookingAsync(buyer, StudioBooking.CLASS, request.ClassId.ToString(CultureInfo.InvariantCulture), ct);
            if (existing is { State: StudioBooking.BOOKED }) return ToResponse(existing);

            var cls = await FindClassAsync(request.ClassId, shopperView: true, tz, ct);
            var client = await EnsureClientAsync(buyer, request, ct);
            return await BookClassCoreAsync(buyer, client.MindbodyClientId!, cls, tz, ct);
        });

    public Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "shopper is required.");
            if (request.ClassId <= 0) throw new StudioException(400, "classId is required.");
            var tz = await _mb.GetSiteTimeZoneAsync(ct);

            var user = await _users.FindByNameAsync(request.Shopper);
            if (user?.UserName is null) throw new StudioException(404, "Unknown shopper.");
            var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerName == user.UserName, ct);
            if (client is not { State: StudioClient.LINKED, MindbodyClientId: not null })
                throw new StudioException(422, "This shopper has not registered with the studio yet; they must make their first booking themselves.");

            var cls = await FindClassAsync(request.ClassId, shopperView: false, tz, ct);
            return await BookClassCoreAsync(user.UserName, client.MindbodyClientId, cls, tz, ct);
        });

    private async Task<Class> FindClassAsync(int classId, bool shopperView, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
        var (classes, _) = await FetchClassesAsync(today, today.AddDays(365), [classId], hideCanceled: true, tz, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null || cls.IsCanceled == true) throw new StudioException(404, "That class is not on the timetable.");
        if (shopperView && !IsAttendable(cls, ToDto(cls, tz), DateTimeOffset.UtcNow))
            throw new StudioException(422, "That class cannot be booked online (it is full, has started or is closed for sign-up).");
        return cls;
    }

    private async Task<StudioBookingResponse> BookClassCoreAsync(string buyer, string clientId, Class cls, TimeZoneInfo tz, CancellationToken ct)
    {
        var dto = ToDto(cls, tz);
        var claim = new StudioBooking
        {
            BuyerName = buyer, Kind = StudioBooking.CLASS, RefKey = dto.Id.ToString(CultureInfo.InvariantCulture),
            MindbodyClientId = clientId, MindbodyClassId = dto.Id, StartTime = dto.StartTime, EndTime = dto.EndTime,
        };

        var (row, owned) = await ClaimBookingAsync(claim, ct);
        if (!owned) return ToResponse(row);

        try
        {
            var r = await _mb.Call((tok, t) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = dto.Id },
            }, cancellationToken: t), ct, write: true);

            if (r.Visit?.Id is not { } visitId || r.Visit.WaitlistEntryId is not null)
            {
                await ReleaseClaimAsync(row, ct);
                throw new StudioException(422, "The class is full.");
            }
            return await MarkBookedAsync(row, visitId, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            // The write may have landed: settle it by looking at the client's own schedule.
            var found = await FindVisitAsync(clientId, dto.StartTime, v => v.ClassId == dto.Id && !IsCancelled(v), tz, ct);
            if (found?.Id is { } id) return await MarkBookedAsync(row, id, ct);
            if (found is null && await ScheduleReadableAsync(clientId, dto.StartTime, tz, ct))
            {
                await ReleaseClaimAsync(row, ct);
                throw new StudioException(502, "The booking did not go through. Please try again.");
            }
            throw; // still unknown: the claim stays Pending and a retry settles it
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException && ex.StatusCode is 404 or 422)
        {
            // A refusal. If the visit exists anyway (an earlier attempt landed), that is a success.
            var found = await TryFindVisitAsync(clientId, dto.StartTime, v => v.ClassId == dto.Id && !IsCancelled(v), tz, ct);
            if (found?.Id is { } id) return await MarkBookedAsync(row, id, ct);
            await ReleaseClaimAsync(row, ct);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode >= 500)
        {
            await ReleaseClaimAsync(row, ct); // a definite failure before anything was booked
            throw;
        }
    }

    public Task<StudioBookingResponse> BookAppointmentAsync(string buyer, BookAppointmentRequest request, CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            if (request.SessionTypeId <= 0) throw new StudioException(400, "sessionTypeId is required.");
            if (request.StartTime is null) throw new StudioException(400, "startTime is required (ISO-8601 with UTC offset).");
            var startUtc = request.StartTime.Value.ToUniversalTime();
            var refKey = $"{request.SessionTypeId}:{startUtc.UtcTicks}";

            var existing = await LoadBookingAsync(buyer, StudioBooking.APPOINTMENT, refKey, ct);
            if (existing is { State: StudioBooking.BOOKED }) return ToResponse(existing);

            var tz = await _mb.GetSiteTimeZoneAsync(ct);
            var type = await RequireSessionTypeAsync(request.SessionTypeId, ct);
            var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (minutes is null or <= 0) throw new StudioException(422, "This session type cannot be booked online.");
            if (startUtc <= DateTimeOffset.UtcNow) throw new StudioException(422, "That time has already passed.");

            // The time must be one the studio offers for this session type and a trainer must be free then.
            var wall = TimeZoneInfo.ConvertTime(startUtc, tz).DateTime;
            var grid = await GetStartTimesOfDayAsync(request.SessionTypeId, ct);
            if (!grid.Contains(wall.TimeOfDay))
                throw new StudioException(422, "That is not a time at which this session can start.");
            var availability = await FindAvailabilityAsync(request.SessionTypeId, wall, request.StaffId, ct)
                ?? throw new StudioException(422, "No trainer is available at that time.");
            if (availability.Location?.Id is not { } locationId || availability.Staff?.Id is not { } staffId)
                throw new StudioException(422, "No trainer is available at that time.");

            var client = await EnsureClientAsync(buyer, request, ct);
            var clientId = client.MindbodyClientId!;
            var end = startUtc.AddMinutes(minutes.Value);
            var claim = new StudioBooking
            {
                BuyerName = buyer, Kind = StudioBooking.APPOINTMENT, RefKey = refKey, MindbodyClientId = clientId,
                StartTime = MindbodyGateway.FromSiteWallClock(wall, tz), EndTime = MindbodyGateway.FromSiteWallClock(wall.AddMinutes(minutes.Value), tz),
            };
            var (row, owned) = await ClaimBookingAsync(claim, ct);
            if (!owned) return ToResponse(row);

            try
            {
                var r = await _mb.Call((tok, t) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = staffId,
                        StartDateTime = startUtc,
                    },
                }, cancellationToken: t), ct, write: true);

                if (r.Appointment?.Id is not { } appointmentId)
                {
                    await ReleaseClaimAsync(row, ct);
                    throw new StudioException(502, "The studio did not confirm the booking.");
                }
                if (r.Appointment.StartDateTime is { } booked && booked.DateTime != wall)
                    _logger.LogWarning("Appointment {Id} was booked at {Booked:s} but {Wanted:s} (site wall clock) was requested", appointmentId, booked.DateTime, wall);
                else
                    _logger.LogInformation("Appointment {Id} booked at {Booked:s} (site wall clock)", appointmentId, wall);
                return await MarkBookedAsync(row, appointmentId, ct);
            }
            catch (StudioUnknownOutcomeException)
            {
                var found = await FindVisitAsync(clientId, claim.StartTime!.Value, v => v.AppointmentId is not null && !IsCancelled(v) && SameInstant(v.StartDateTime, tz, claim.StartTime!.Value), tz, ct);
                if (found?.AppointmentId is { } id) return await MarkBookedAsync(row, id, ct);
                if (found is null && await ScheduleReadableAsync(clientId, claim.StartTime!.Value, tz, ct))
                {
                    await ReleaseClaimAsync(row, ct);
                    throw new StudioException(502, "The booking did not go through. Please try again.");
                }
                throw;
            }
            catch (StudioException ex) when (ex is not StudioUnknownOutcomeException)
            {
                var found = await TryFindVisitAsync(clientId, claim.StartTime!.Value, v => v.AppointmentId is not null && !IsCancelled(v) && SameInstant(v.StartDateTime, tz, claim.StartTime!.Value), tz, ct);
                if (found?.AppointmentId is { } id) return await MarkBookedAsync(row, id, ct);
                await ReleaseClaimAsync(row, ct);
                throw;
            }
        });

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, DateTime wallStart, long? staffId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wallStart);
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _mb.Call((tok, t) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = MindbodyGateway.DateOnlyForQuery(day),
                RequestEndDate = MindbodyGateway.DateOnlyForQuery(day),
                RequestLimit = PageSize,
                RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.Availabilities ?? [];
            // Availabilities are site-local wall clock; the last bookable start is BookableEndDateTime.
            var hit = items.FirstOrDefault(a =>
                a.StartDateTime is { } s && s.DateTime <= wallStart
                && (a.BookableEndDateTime ?? a.EndDateTime) is { } e && wallStart <= e.DateTime
                && (staffId is null || a.Staff?.Id == staffId));
            if (hit is not null) return hit;
            offset += items.Count;
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) return null;
        }
        return null;
    }

    // ---- the shopper as a studio client -------------------------------------------------

    private async Task<StudioClient> EnsureClientAsync(string buyer, StudioClientDetails details, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerName == buyer, ct);
        if (row is { State: StudioClient.LINKED, MindbodyClientId: not null }) return row;

        // First booking: the details the studio asks of every new client are needed.
        var email = (await _users.FindByNameAsync(buyer))?.Email;
        var prepared = await ValidateDetailsAsync(details, email, ct);

        var retry = row is not null;
        if (row is null)
        {
            _db.StudioClients.Add(new StudioClient { BuyerName = buyer, HomeLocationId = prepared.HomeLocationId });
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                row = await WaitForLinkedClientAsync(buyer, ct);
                if (row is { State: StudioClient.LINKED, MindbodyClientId: not null }) return row;
                retry = true; // someone else's attempt never finished: settle it like a retry
            }
        }
        else
        {
            row = await WaitForLinkedClientAsync(buyer, ct);
            if (row is { State: StudioClient.LINKED, MindbodyClientId: not null }) return row;
        }

        string? clientId = null;
        try
        {
            var dups = await _mb.Call((tok, t) => _mb.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestFirstName = prepared.FirstName,
                RequestLastName = prepared.LastName,
                RequestEmail = prepared.Email,
            }, cancellationToken: t), ct);
            var existing = dups.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id));
            if (existing is not null)
            {
                if (!retry)
                {
                    await DeleteClientClaimAsync(buyer, ct);
                    throw new StudioException(409, "A client with these details already exists at the studio. Please contact the studio to link your account.");
                }
                clientId = existing.Id; // our own earlier attempt created it
            }
            else
            {
                var added = await _mb.Call((tok, t) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new AddClientRequest
                    {
                        FirstName = prepared.FirstName,
                        LastName = prepared.LastName,
                        Email = prepared.Email,
                        AddressLine1 = prepared.AddressLine1,
                        City = prepared.City,
                        State = prepared.State,
                        PostalCode = prepared.PostalCode,
                        BirthDate = new DateTimeOffset(prepared.DateOfBirth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = prepared.MobilePhone,
                        ReferredBy = prepared.HowHeard,
                        HomeLocation = new Location { Id = prepared.HomeLocationId },
                    },
                }, cancellationToken: t), ct, write: true);
                clientId = added.Client?.Id;
            }
        }
        catch (StudioUnknownOutcomeException)
        {
            // AddClient may have landed: look the client up by the reference we sent.
            var dups = await TryAsync(() => _mb.Call((tok, t) => _mb.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = tok,
                RequestFirstName = prepared.FirstName, RequestLastName = prepared.LastName, RequestEmail = prepared.Email,
            }, cancellationToken: t), ct));
            clientId = dups?.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id))?.Id;
            if (clientId is null) throw; // unknown: the claim stays Pending, the shopper's retry settles it
        }
        catch (StudioException ex) when (ex is not StudioUnknownOutcomeException && ex.StatusCode != 409)
        {
            if (ex.StatusCode is 404 or 422 || ex.StatusCode >= 500) await DeleteClientClaimAsync(buyer, ct);
            throw;
        }

        if (string.IsNullOrEmpty(clientId))
            throw new StudioException(502, "The studio did not confirm your registration. Please try again.");

        var tracked = await _db.StudioClients.FirstAsync(c => c.BuyerName == buyer, ct);
        tracked.MindbodyClientId = clientId;
        tracked.State = StudioClient.LINKED;
        tracked.HomeLocationId = prepared.HomeLocationId;
        await _db.SaveChangesAsync(ct);
        return tracked;
    }

    private async Task<StudioClient?> WaitForLinkedClientAsync(string buyer, CancellationToken ct)
    {
        StudioClient? row = null;
        for (var i = 0; i < 6; i++)
        {
            row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerName == buyer, ct);
            if (row is null or { State: StudioClient.LINKED }) return row;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        return row;
    }

    private async Task DeleteClientClaimAsync(string buyer, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.BuyerName == buyer && c.State == StudioClient.PENDING, ct);
        if (row is null) return;
        _db.StudioClients.Remove(row);
        try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private sealed record PreparedDetails(
        string FirstName, string LastName, string? Email, int HomeLocationId, string AddressLine1, string City,
        string State, string PostalCode, DateOnly DateOfBirth, string MobilePhone, string HowHeard);

    private async Task<PreparedDetails> ValidateDetailsAsync(StudioClientDetails d, string? email, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need("firstName", d.FirstName); Need("lastName", d.LastName); Need("addressLine1", d.AddressLine1);
        Need("city", d.City); Need("state", d.State); Need("postalCode", d.PostalCode);
        Need("mobilePhone", d.MobilePhone); Need("howHeard", d.HowHeard);
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(422, "Your account has no e-mail address, which the studio needs.");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "dateOfBirth cannot be in the future.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        var howHeard = referrals.FirstOrDefault(r => string.Equals(r, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (howHeard is null)
            throw new StudioException(400, "howHeard must be one of: " + string.Join(", ", referrals) + ".");

        // Anything the studio requires that this endpoint does not collect is refused by name, never invented.
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unsupported = (await _mb.GetRequiredClientFieldsAsync(ct)).Where(f => !collected.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "The studio requires details this app cannot collect yet: " + string.Join(", ", unsupported) + ".");

        return new PreparedDetails(d.FirstName!.Trim(), d.LastName!.Trim(), email.Trim(), d.HomeLocationId!.Value,
            d.AddressLine1!.Trim(), d.City!.Trim(), d.State!.Trim(), d.PostalCode!.Trim(), d.DateOfBirth.Value,
            d.MobilePhone!.Trim(), howHeard);
    }

    private static async Task<T?> TryAsync<T>(Func<Task<T>> f) where T : class
    {
        try { return await f(); }
        catch (StudioException) { return null; }
    }

    // ---- booking records (the claim) ---------------------------------------------------

    private Task<StudioBooking?> LoadBookingAsync(string buyer, string kind, string refKey, CancellationToken ct) =>
        _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BuyerName == buyer && b.Kind == kind && b.RefKey == refKey, ct);

    /// <summary>
    /// Takes the claim for this shopper and class/time before Mindbody is called. The primary key refuses a second claim.
    /// Returns (row, true) when this caller owns the claim and must make the call, otherwise (settled row, false).
    /// </summary>
    private async Task<(StudioBooking Row, bool Owned)> ClaimBookingAsync(StudioBooking claim, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            _db.ChangeTracker.Clear();
            _db.StudioBookings.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (claim, true);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
            }

            var existing = await LoadBookingAsync(claim.BuyerName, claim.Kind, claim.RefKey, ct);
            if (existing is null) continue; // released in between: claim again

            switch (existing.State)
            {
                case StudioBooking.BOOKED:
                    return (existing, false);

                case StudioBooking.CANCELLED:
                    // A cancelled booking can be booked again: drop the old record and claim afresh.
                    try
                    {
                        _db.StudioBookings.Remove(existing);
                        await _db.SaveChangesAsync(ct);
                    }
                    catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
                    continue;

                default:
                    var settled = await SettlePendingAsync(existing, ct);
                    if (settled is not null) return (settled, false);
                    continue;
            }
        }
        throw new StudioException(409, "Your booking is still being processed. Please try again in a moment.");
    }

    /// <summary>Another request (or an attempt that died) holds a Pending claim: wait for it, then check with the studio.</summary>
    private async Task<StudioBooking?> SettlePendingAsync(StudioBooking pending, CancellationToken ct)
    {
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            var now = await LoadBookingAsync(pending.BuyerName, pending.Kind, pending.RefKey, ct);
            if (now is null) return null;
            if (now.State == StudioBooking.BOOKED) return now;
        }

        var tz = await _mb.GetSiteTimeZoneAsync(ct);
        var start = pending.StartTime ?? DateTimeOffset.UtcNow;
        ScheduleEntry? found = pending.Kind == StudioBooking.CLASS
            ? await TryFindVisitAsync(pending.MindbodyClientId, start, v => v.ClassId == pending.MindbodyClassId && !IsCancelled(v), tz, ct)
            : await TryFindVisitAsync(pending.MindbodyClientId, start, v => v.AppointmentId is not null && !IsCancelled(v) && SameInstant(v.StartDateTime, tz, start), tz, ct);
        var id = pending.Kind == StudioBooking.CLASS ? found?.Id : found?.AppointmentId;
        if (id is { } bookingId) return await MarkBookedAsync(pending, bookingId, ct, asResponse: false);

        if (DateTime.UtcNow - pending.CreatedUtc > StaleClaim)
        {
            await ReleaseClaimAsync(pending, ct); // the earlier attempt is gone and nothing was booked
            return null;
        }
        throw new StudioException(409, "Your booking is still being processed. Please try again in a moment.");
    }

    private async Task<StudioBookingResponse> MarkBookedAsync(StudioBooking row, long bookingId, CancellationToken ct) =>
        ToResponse(await MarkBookedAsync(row, bookingId, ct, asResponse: false));

    private async Task<StudioBooking> MarkBookedAsync(StudioBooking row, long bookingId, CancellationToken ct, bool asResponse)
    {
        _ = asResponse;
        var tracked = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BuyerName == row.BuyerName && b.Kind == row.Kind && b.RefKey == row.RefKey, ct);
        if (tracked is null)
        {
            tracked = new StudioBooking
            {
                BuyerName = row.BuyerName, Kind = row.Kind, RefKey = row.RefKey, MindbodyClientId = row.MindbodyClientId,
                MindbodyClassId = row.MindbodyClassId, StartTime = row.StartTime, EndTime = row.EndTime,
            };
            _db.StudioBookings.Add(tracked);
        }
        tracked.BookingId = bookingId;
        tracked.State = StudioBooking.BOOKED;
        await _db.SaveChangesAsync(ct);
        return tracked;
    }

    private async Task ReleaseClaimAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            var tracked = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.BuyerName == row.BuyerName && b.Kind == row.Kind && b.RefKey == row.RefKey && b.State == StudioBooking.PENDING, ct);
            if (tracked is null) return;
            _db.StudioBookings.Remove(tracked);
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    private static StudioBookingResponse ToResponse(StudioBooking b) => new()
    {
        BookingId = b.BookingId ?? 0,
        Kind = b.Kind,
        Status = "Booked",
        ClassId = b.MindbodyClassId,
        StartTime = b.StartTime,
        EndTime = b.EndTime,
    };

    // ---- reading the client's own schedule (ownership checks and settling unknown outcomes) --

    private static bool IsCancelled(ScheduleEntry v) =>
        v.AppointmentStatus == MindbodyPublicApi.Models.Enums.AppointmentStatus.Cancelled
        || v.AppointmentStatus == MindbodyPublicApi.Models.Enums.AppointmentStatus.LateCancelled
        || v.LateCancelled == true;

    private static bool SameInstant(DateTimeOffset? wallParsed, TimeZoneInfo tz, DateTimeOffset instant) =>
        wallParsed is { } w && MindbodyGateway.FromSiteWallClock(w, tz).UtcDateTime == instant.UtcDateTime;

    private async Task<(List<ScheduleEntry> Visits, bool Complete)> ReadScheduleAsync(string clientId, DateTimeOffset around, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(around, tz).DateTime);
        var all = new List<ScheduleEntry>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _mb.Call((tok, t) => _mb.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = MindbodyGateway.DateOnlyForQuery(day.AddDays(-1)),
                RequestEndDate = MindbodyGateway.DateOnlyForQuery(day.AddDays(1)),
                RequestLimit = PageSize,
                RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.Visits ?? [];
            all.AddRange(items.Select(ToVisit));
            offset += items.Count;
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) return (all, true);
        }
        return (all, false);
    }

    private static ScheduleEntry ToVisit(VisitWithWaitlistInfo v) => new()
    {
        Id = v.Id, ClassId = v.ClassId, AppointmentId = v.AppointmentId, AppointmentStatus = v.AppointmentStatus,
        LateCancelled = v.LateCancelled, StartDateTime = v.StartDateTime,
    };

    /// <summary>The slice of a schedule entry this service reads.</summary>
    private sealed class ScheduleEntry
    {
        public long? Id { get; init; }
        public int? ClassId { get; init; }
        public int? AppointmentId { get; init; }
        public MindbodyPublicApi.Models.Enums.AppointmentStatus? AppointmentStatus { get; init; }
        public bool? LateCancelled { get; init; }
        public DateTimeOffset? StartDateTime { get; init; }
    }

    private async Task<ScheduleEntry?> FindVisitAsync(string clientId, DateTimeOffset around, Func<ScheduleEntry, bool> match, TimeZoneInfo tz, CancellationToken ct)
    {
        var (visits, _) = await ReadScheduleAsync(clientId, around, tz, ct);
        return visits.FirstOrDefault(match);
    }

    /// <summary>Like <see cref="FindVisitAsync"/> but a failure to read means "not known", not an error.</summary>
    private async Task<ScheduleEntry?> TryFindVisitAsync(string clientId, DateTimeOffset around, Func<ScheduleEntry, bool> match, TimeZoneInfo tz, CancellationToken ct)
    {
        try { return await FindVisitAsync(clientId, around, match, tz, ct); }
        catch (StudioException) { return null; }
    }

    /// <summary>True when the schedule could be read in full, so "not found" really means absent.</summary>
    private async Task<bool> ScheduleReadableAsync(string clientId, DateTimeOffset around, TimeZoneInfo tz, CancellationToken ct)
    {
        try { return (await ReadScheduleAsync(clientId, around, tz, ct)).Complete; }
        catch (StudioException) { return false; }
    }

    // ===================================================================================
    // 4. Cancel
    // ===================================================================================

    public Task<CancelStudioBookingResponse> CancelClassBookingAsync(string buyer, long bookingId, CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            var row = await FindOwnBookingAsync(buyer, StudioBooking.CLASS, bookingId, ct);
            if (row.State == StudioBooking.CANCELLED) return Cancelled(bookingId);

            var tz = await _mb.GetSiteTimeZoneAsync(ct);
            var start = row.StartTime ?? DateTimeOffset.UtcNow;
            try
            {
                await _mb.Call((tok, t) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = row.MindbodyClassId ?? 0,
                        ClientId = row.MindbodyClientId,
                        VisitId = (int)bookingId,
                    },
                }, cancellationToken: t), ct, write: true, successWhenUnreadable: true);
            }
            catch (StudioException ex) when (ex.StatusCode is 404 or 422 or 504 or 502)
            {
                // The visit may already be gone (cancelled earlier, or by the studio): that is what was asked for.
                var (visits, complete) = await ReadScheduleOrEmptyAsync(row.MindbodyClientId, start, tz, ct);
                var stillBooked = visits.Any(v => v.Id == bookingId && !IsCancelled(v));
                if (!complete || stillBooked) throw;
            }
            return await MarkCancelledAsync(row, ct);
        });

    public Task<CancelStudioBookingResponse> CancelAppointmentBookingAsync(string buyer, long bookingId, CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            var row = await FindOwnBookingAsync(buyer, StudioBooking.APPOINTMENT, bookingId, ct);
            if (row.State == StudioBooking.CANCELLED) return Cancelled(bookingId);

            var tz = await _mb.GetSiteTimeZoneAsync(ct);
            var start = row.StartTime ?? DateTimeOffset.UtcNow;
            try
            {
                await _mb.Call((tok, t) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: t), ct, write: true, successWhenUnreadable: true);
            }
            catch (StudioException ex) when (ex.StatusCode is 404 or 422 or 504 or 502)
            {
                var (visits, complete) = await ReadScheduleOrEmptyAsync(row.MindbodyClientId, start, tz, ct);
                var stillBooked = visits.Any(v => v.AppointmentId == bookingId && !IsCancelled(v));
                if (!complete || stillBooked) throw;
            }
            return await MarkCancelledAsync(row, ct);
        });

    private async Task<(List<ScheduleEntry> Visits, bool Complete)> ReadScheduleOrEmptyAsync(string clientId, DateTimeOffset around, TimeZoneInfo tz, CancellationToken ct)
    {
        try { return await ReadScheduleAsync(clientId, around, tz, ct); }
        catch (StudioException) { return ([], false); }
    }

    /// <summary>Ownership: the booking must be in the caller's own records, whatever id the request names.</summary>
    private async Task<StudioBooking> FindOwnBookingAsync(string buyer, string kind, long bookingId, CancellationToken ct) =>
        await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.BuyerName == buyer && b.Kind == kind && b.BookingId == bookingId, ct)
        ?? throw new StudioException(404, "No such booking.");

    private async Task<CancelStudioBookingResponse> MarkCancelledAsync(StudioBooking row, CancellationToken ct)
    {
        var tracked = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BuyerName == row.BuyerName && b.Kind == row.Kind && b.RefKey == row.RefKey, ct);
        if (tracked is not null)
        {
            tracked.State = StudioBooking.CANCELLED;
            await _db.SaveChangesAsync(ct);
        }
        return Cancelled(row.BookingId ?? 0);
    }

    private static CancelStudioBookingResponse Cancelled(long bookingId) => new() { BookingId = bookingId, Status = "Cancelled" };

    // ===================================================================================
    // 5. Trainers (front desk)
    // ===================================================================================

    public Task<ListStudioTrainersResponse> ListTrainersAsync(CancellationToken requestAborted) =>
        MindbodyGateway.WithBudget(requestAborted, async ct =>
        {
            var all = new List<Staff>();
            var truncated = true;
            var offset = 0;
            for (var page = 0; page < MaxPages; page++)
            {
                var o = offset;
                var r = await _mb.Call((tok, t) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    RequestIncludeInactive = true,
                    RequestLimit = PageSize,
                    RequestOffset = o,
                }, cancellationToken: t), ct);
                var items = r.StaffMembers ?? [];
                all.AddRange(items);
                offset += items.Count;
                if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) { truncated = false; break; }
            }

            var trainers = all.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();
            // Without the viewing permission Mindbody silently hides the contact details: say so rather than return masked data.
            if (all.Count > 0 && !all.Any(s => !string.IsNullOrEmpty(s.Email) || !string.IsNullOrEmpty(s.MobilePhone) || !string.IsNullOrEmpty(s.HomePhone) || !string.IsNullOrEmpty(s.Address)))
            {
                _logger.LogWarning("Mindbody returned trainers without contact details; the staff user lacks the permission to view them");
                throw new StudioException(502, "Trainer contact details are not available from the studio right now.");
            }

            return new ListStudioTrainersResponse
            {
                Truncated = truncated,
                Trainers = trainers.Select(s => new StudioTrainerDto
                {
                    Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName, Bio = s.Bio,
                    ImageUrl = s.ImageUrl, Active = s.Active, ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor,
                    Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                    Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                }).ToList(),
            };
        });
}
