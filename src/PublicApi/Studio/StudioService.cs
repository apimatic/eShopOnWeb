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
using Microsoft.Extensions.Options;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features. One instance per inbound request (it owns that request's time budget).</summary>
public sealed class StudioService
{
    private const int MaxRangeDays = 366;
    private const int ClassSearchDays = 120;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(45);

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _log;

    public StudioService(MindbodyGateway gateway, SiteClock clock, CatalogContext db,
        IOptions<MindbodySettings> settings, TimeProvider time, ILogger<StudioService> log)
    {
        _gw = gateway;
        _clock = clock;
        _db = db;
        _settings = settings.Value;
        _time = time;
        _log = log;
    }

    /// <summary>Runs one feature under the total budget for the whole request, remedies included.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> feature, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(_settings.RequestBudget);
        try
        {
            return await feature(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(408, "The studio did not answer within the time allowed; the request can be repeated.");
        }
    }

    // ------------------------------------------------------------------ classes

    public async Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        ValidateRange(start, end);

        var (classes, total, truncated) = await ReadClassesAsync(start, end, null, true, ct);
        var items = classes
            .Where(Attendable)
            .Select(c => ToDto(zone, c))
            .Where(c => DateOnly.FromDateTime(c.StartTime.DateTime) >= start && DateOnly.FromDateTime(c.StartTime.DateTime) <= end)
            .OrderBy(c => c.StartTime)
            .ToList();
        return new ClassListResponse(items, total, truncated);
    }

    private static bool Attendable(Class c) =>
        c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null &&
        c.IsCanceled != true && c.Active != false && c.IsAvailable != false &&
        (c.WebCapacity ?? 0) > 0 && (c.WebBooked ?? 0) < c.WebCapacity &&
        (c.MaxCapacity is null || (c.TotalBooked ?? 0) < c.MaxCapacity);

    private static StudioClassDto ToDto(TimeZoneInfo zone, Class c) => new(
        c.Id!.Value, c.ClassDescription?.Name,
        SiteClock.FromProvider(zone, c.StartDateTime!.Value), SiteClock.FromProvider(zone, c.EndDateTime!.Value),
        c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name,
        c.WebCapacity is null ? null : Math.Max(0, c.WebCapacity.Value - (c.WebBooked ?? 0)));

    private Task<(List<Class> Items, int? Total, bool Truncated)> ReadClassesAsync(
        DateOnly start, DateOnly end, int? classId, bool schedulingWindow, CancellationToken ct) =>
        MindbodyGateway.PageAsync<Class>(async (limit, offset) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = _clock.ForRequest(start),
                RequestEndDateTime = _clock.ForRequest(end),
                RequestClassIds = classId is null ? null : [classId.Value],
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    private async Task<Class> FindClassAsync(int classId, bool admin, CancellationToken ct)
    {
        var today = await _clock.TodayAsync(ct);
        var (classes, _, _) = await ReadClassesAsync(today, today.AddDays(ClassSearchDays), classId, !admin, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
            throw new StudioException(404, admin ? "That class is not in the timetable." : "That class is not open for booking.");
        if (cls.IsCanceled == true)
            throw new StudioException(409, "That class has been cancelled.");
        if (!admin && !Attendable(cls))
            throw new StudioException(409, "That class cannot be booked online (closed or full).");
        if (cls.StartDateTime is null || cls.EndDateTime is null)
            throw new StudioException(409, "That class has no scheduled time.");
        return cls;
    }

    // ------------------------------------------------------------------ session times

    public async Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ValidateRange(from, to);
        var zone = await _clock.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(sessionTypeId, ct);

        var response = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct), ct);

        var grid = response.SessionTypeActiveSessionTimes?
            .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = grid
            .Select(t => TimeOnly.TryParse(t, CultureInfo.InvariantCulture, out var parsed) ? (TimeOnly?)parsed : null)
            .Where(t => t is not null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);

        var slots = new List<SlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var wall = day.ToDateTime(time, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(wall)) continue; // skipped by a clock change
                var start = SiteClock.Anchor(zone, wall);
                slots.Add(new SlotDto(start, start + length));
            }
        }
        return new SlotListResponse(sessionTypeId, type.Name, slots);
    }

    private async Task<SessionType> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, _, _) = await MindbodyGateway.PageAsync<SessionType>(async (limit, offset) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, maxPages: 20);

        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type?.Value == "Appointment");
        return type ?? throw new StudioException(404, "There is no bookable one-to-one session type with that id.");
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");
    }

    // ------------------------------------------------------------------ trainers

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, total, truncated) = await MindbodyGateway.PageAsync<Staff>(async (limit, offset) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });

        var trainers = staff
            .Where(s => s.Id is not null && (s.AppointmentInstructor == true || s.ClassTeacher == true))
            .Select(s => new TrainerDto(s.Id!.Value, s.FirstName, s.LastName, s.DisplayName, s.Active,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode,
                s.Country, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new TrainerListResponse(trainers, total, truncated);
    }

    // ------------------------------------------------------------------ studio client

    private async Task<StudioClient> EnsureClientAsync(string user, StudioProfileFields? profile, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
            if (row?.State == StudioStates.Active) return row;

            if (row is null)
            {
                var details = ReadProfile(user, profile);
                row = new StudioClient
                {
                    UserName = user, State = StudioStates.Pending, HomeLocationId = details.HomeLocationId!.Value,
                    FirstName = details.FirstName!, LastName = details.LastName!, Email = details.Email!,
                    CreatedUtc = _time.GetUtcNow(),
                };
                _db.StudioClients.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsStoreConflict(ex))
                {
                    // Another request claimed this user first: wait for its result instead of creating a second client.
                    _db.Entry(row).State = EntityState.Detached;
                    continue;
                }
                return await CreateClientAsync(row, details, ct);
            }

            // A claim held by another request: wait for it to finish.
            var waited = await WaitForClientAsync(user, ct);
            if (waited is not null) return waited;

            // It never finished (that process died): take it over.
            var stale = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == user, ct);
            if (stale is null || stale.State == StudioStates.Active) { if (stale is not null) _db.Entry(stale).State = EntityState.Detached; continue; }
            var d = ReadProfile(user, profile);
            stale.Version++;
            stale.CreatedUtc = _time.GetUtcNow();
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                _db.Entry(stale).State = EntityState.Detached;
                continue;
            }
            return await CreateClientAsync(stale, d, ct);
        }
        throw new StudioException(409, "Your studio profile is being created; try again shortly.");
    }

    private async Task<StudioClient?> WaitForClientAsync(string user, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
            if (row is null) return null;
            if (row.State == StudioStates.Active) return row;
            if (_time.GetUtcNow() - row.CreatedUtc > StaleClaim) return null;
            await Task.Delay(400, ct);
        }
    }

    private StudioProfileFields ReadProfile(string user, StudioProfileFields? p)
    {
        if (p is null)
            throw new StudioException(400, "This is your first booking: the studio needs your details (homeLocationId, firstName, lastName, " +
                "addressLine1, city, state, postalCode, birthDate, mobilePhone, referredBy) with it.");

        var email = !string.IsNullOrWhiteSpace(p.Email) ? p.Email! : user.Contains('@') ? user : null;
        var missing = new List<string>();
        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(p.LastName)) missing.Add("lastName");
        if (string.IsNullOrWhiteSpace(email)) missing.Add("email");
        if (string.IsNullOrWhiteSpace(p.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (p.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "The studio needs these details with a first booking: " + string.Join(", ", missing) + ".");

        return new StudioProfileFields
        {
            HomeLocationId = p.HomeLocationId, FirstName = p.FirstName!.Trim(), LastName = p.LastName!.Trim(), Email = email!.Trim(),
            AddressLine1 = p.AddressLine1!.Trim(), City = p.City!.Trim(), State = p.State!.Trim(), PostalCode = p.PostalCode!.Trim(),
            BirthDate = p.BirthDate, MobilePhone = p.MobilePhone!.Trim(), ReferredBy = p.ReferredBy!.Trim(),
        };
    }

    private async Task<StudioClient> CreateClientAsync(StudioClient claim, StudioProfileFields d, CancellationToken ct)
    {
        try
        {
            await _clock.GetZoneAsync(ct); // dates sent to the studio are anchored in its zone
            // Everything the studio will check is checked first, so a bad value is a 4xx we explain.
            var locations = await _gw.ReadAsync(token => _gw.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: ct), ct);
            if (locations.Locations?.Any(l => l.Id == d.HomeLocationId) != true)
                throw new StudioException(400, "homeLocationId is not one of the studio's locations: " +
                    string.Join(", ", (locations.Locations ?? []).Select(l => $"{l.Id} ({l.Name})")) + ".");

            var referrals = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: ct), ct);
            var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy, StringComparison.OrdinalIgnoreCase));
            if (referral is null)
                throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

            var required = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: ct), ct);
            var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy",
                "HomeLocation",
            };
            var unmet = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
            if (unmet.Count > 0)
                throw new StudioException(422, "The studio also requires: " + string.Join(", ", unmet) + ".");

            string? clientId;
            try
            {
                var added = await _gw.WriteAsync(token => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientRequest
                    {
                        FirstName = d.FirstName!, LastName = d.LastName!, Email = d.Email,
                        AddressLine1 = d.AddressLine1, City = d.City, State = d.State, PostalCode = d.PostalCode,
                        BirthDate = SiteClock.ForBody(new DateTimeOffset(d.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)), MobilePhone = d.MobilePhone, ReferredBy = referral,
                        HomeLocation = new Location { Id = d.HomeLocationId },
                    },
                }, cancellationToken: ct), ct);
                clientId = added.Client?.Id;
            }
            catch (ProviderRefusalException ex)
            {
                // REMEDY: the studio already has this client (same name and email): use that one.
                _log.LogWarning("AddClient refused ({Code}); looking for the existing client.", ex.Code);
                clientId = await FindExistingClientAsync(d, ct) ?? throw ex;
            }
            catch (UnknownOutcomeException)
            {
                // SETTLE: the connection failed, the client may exist.
                clientId = await FindExistingClientAsync(d, ct)
                    ?? throw new StudioException(424, "The studio did not confirm your profile; please try again.");
            }

            if (string.IsNullOrWhiteSpace(clientId))
                throw new StudioException(424, "The studio did not return a client id.");

            claim.MindbodyClientId = clientId;
            claim.State = StudioStates.Active;
            claim.Version++;
            await _db.SaveChangesAsync(ct);
            return claim;
        }
        catch
        {
            // Release the claim so the shopper can try again.
            if (claim.State != StudioStates.Active)
            {
                _db.StudioClients.Remove(claim);
                try { await _db.SaveChangesAsync(CancellationToken.None); } catch (Exception ex) when (IsStoreConflict(ex)) { }
            }
            throw;
        }
    }

    private async Task<string?> FindExistingClientAsync(StudioProfileFields d, CancellationToken ct)
    {
        var found = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestFirstName = d.FirstName,
            RequestLastName = d.LastName,
            RequestEmail = d.Email,
        }, cancellationToken: ct), ct);
        return found.ClientDuplicates?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id))?.Id;
    }

    // ------------------------------------------------------------------ booking claims

    // A refused claim: the store's primary key (relational: DbUpdateException; the in-memory store throws ArgumentException).
    private static bool IsStoreConflict(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    private sealed record Claim(StudioBooking Row, BookingDto? Done, bool TookOver);

    /// <summary>claim, then SDK call, then record: the claim is a store write that a second caller cannot repeat.</summary>
    private async Task<Claim> ClaimBookingAsync(StudioBooking wanted, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            wanted.State = StudioStates.Pending;
            wanted.UpdatedUtc = _time.GetUtcNow();
            _db.StudioBookings.Add(wanted);
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(wanted, null, false);
            }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                _db.Entry(wanted).State = EntityState.Detached;
            }

            var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == wanted.Key, ct);
            if (existing is null) continue;

            if (existing.State == StudioStates.Booked)
                return new Claim(existing, ToDto(existing), false);

            if (existing.State == StudioStates.Pending)
            {
                // The same request again (the app re-sends when it hears nothing): wait for the first to finish.
                if (_time.GetUtcNow() - existing.UpdatedUtc <= StaleClaim)
                {
                    await Task.Delay(400, ct);
                    _db.Entry(existing).State = EntityState.Detached;
                    var fresh = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == wanted.Key, ct);
                    if (fresh?.State == StudioStates.Booked) return new Claim(existing, ToDto(fresh), false);
                    continue;
                }
            }

            // Cancelled (book again) or a stale Pending (its process died): take the row over.
            var tookOver = existing.State == StudioStates.Pending;
            Apply(existing, wanted);
            existing.State = StudioStates.Pending;
            existing.UpdatedUtc = _time.GetUtcNow();
            existing.ProviderId = null;
            existing.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(existing, null, tookOver);
            }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                _db.Entry(existing).State = EntityState.Detached;
            }
        }
        throw new StudioException(409, "This booking is still being processed; try again shortly.");
    }

    private static void Apply(StudioBooking to, StudioBooking from)
    {
        to.ClientId = from.ClientId;
        to.Reference = from.Reference;
        to.ClassId = from.ClassId;
        to.SessionTypeId = from.SessionTypeId;
        to.StaffId = from.StaffId;
        to.LocationId = from.LocationId;
        to.StartTime = from.StartTime;
        to.EndTime = from.EndTime;
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        _db.StudioBookings.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) when (IsStoreConflict(ex)) { _db.Entry(row).State = EntityState.Detached; }
    }

    private async Task<BookingDto> CompleteAsync(StudioBooking row, long providerId, CancellationToken ct)
    {
        row.ProviderId = providerId;
        row.State = StudioStates.Booked;
        row.UpdatedUtc = _time.GetUtcNow();
        row.Version++;
        await _db.SaveChangesAsync(ct);
        return ToDto(row);
    }

    private static BookingDto ToDto(StudioBooking b) =>
        new(b.ProviderId ?? 0, b.Kind, b.ClassId, b.SessionTypeId, b.StartTime, b.EndTime, b.State);

    // ------------------------------------------------------------------ book a class

    public async Task<BookingDto> BookClassAsync(string user, ClassBookingRequest request, CancellationToken ct)
    {
        var client = await EnsureClientAsync(user, request, ct);
        return await BookClassForAsync(client, request.ClassId, admin: false, ct);
    }

    public async Task<BookingDto> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw new StudioException(400, "'shopper' (the shopper's user name) is required.");
        var client = await _db.StudioClients.FirstOrDefaultAsync(
            c => c.UserName == request.Shopper && c.State == StudioStates.Active, ct)
            ?? throw new StudioException(404, "That shopper has no studio profile yet: they must make their first booking themselves.");
        return await BookClassForAsync(client, request.ClassId, admin: true, ct);
    }

    private async Task<BookingDto> BookClassForAsync(StudioClient client, int classId, bool admin, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var cls = await FindClassAsync(classId, admin, ct);
        var start = SiteClock.FromProvider(zone, cls.StartDateTime!.Value);
        var end = SiteClock.FromProvider(zone, cls.EndDateTime!.Value);

        var claim = await ClaimBookingAsync(new StudioBooking
        {
            Key = $"c:{client.UserName}:{classId}", UserName = client.UserName, Kind = StudioKinds.Class,
            ClassId = classId, ClientId = client.MindbodyClientId!, Reference = Guid.NewGuid().ToString("N"),
            StartTime = start, EndTime = end, LocationId = cls.Location?.Id,
        }, ct);
        if (claim.Done is not null) return claim.Done;
        var row = claim.Row;

        try
        {
            if (claim.TookOver)
            {
                var already = await FindClassVisitAsync(row.ClientId, classId, start, ct);
                if (already is not null) return await CompleteAsync(row, already.Value, ct);
            }

            long visitId;
            try
            {
                visitId = await SendClassBookingAsync(row.ClientId, classId, ct);
            }
            catch (ProviderRefusalException ex)
            {
                // REMEDY 1: already booked into this class: answer with that booking.
                var found = await FindClassVisitAsync(row.ClientId, classId, start, ct);
                if (found is not null)
                {
                    _log.LogWarning("AddClientToClass refused ({Code}); the client is already booked, answering with that booking.", ex.Code);
                    visitId = found.Value;
                }
                else if (IsClientMissing(ex) && await RecoverClientAsync(client, ct))
                {
                    // REMEDY 2: the studio client is gone or was just re-created: send the booking once more.
                    visitId = await SendClassBookingAsync(client.MindbodyClientId!, classId, ct);
                    row.ClientId = client.MindbodyClientId!;
                }
                else throw;
            }
            catch (UnknownOutcomeException)
            {
                // SETTLE: the connection failed; the booking may exist.
                var found = await FindClassVisitAsync(row.ClientId, classId, start, ct);
                if (found is null) throw new StudioException(424, "The studio did not confirm the booking; please try again.");
                visitId = found.Value;
            }

            return await CompleteAsync(row, visitId, ct);
        }
        catch (Exception ex) when (ex is StudioException or UnknownOutcomeException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<long> SendClassBookingAsync(string clientId, int classId, CancellationToken ct)
    {
        var response = await _gw.WriteAsync(token => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
        }, cancellationToken: ct), ct);

        var visit = response.Visit;
        if (visit?.Id is null)
            throw new StudioException(409, "The studio did not book that class.");
        if (visit.WaitlistEntryId is not null)
            throw new StudioException(409, "That class is full; you were not booked.");
        return visit.Id.Value;
    }

    private static bool IsClientMissing(ProviderRefusalException ex) =>
        ex.Code?.Contains("ClientNotFound", StringComparison.OrdinalIgnoreCase) == true ||
        ex.Code?.Contains("InvalidClient", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The stored studio client no longer resolves: look it up again by name and email.</summary>
    private async Task<bool> RecoverClientAsync(StudioClient client, CancellationToken ct)
    {
        var id = await FindExistingClientAsync(new StudioProfileFields
        {
            FirstName = client.FirstName, LastName = client.LastName, Email = client.Email,
        }, ct);
        if (id is null) return false;
        var tracked = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == client.UserName, ct);
        if (tracked is not null)
        {
            tracked.MindbodyClientId = id;
            tracked.Version++;
            await _db.SaveChangesAsync(ct);
        }
        client.MindbodyClientId = id;
        return true;
    }

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(classStart.DateTime);
        var (visits, _, _) = await MindbodyGateway.PageAsync<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = _clock.ForRequest(day),
                RequestEndDate = _clock.ForRequest(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    // ------------------------------------------------------------------ book a one-to-one session

    public async Task<BookingDto> BookAppointmentAsync(string user, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.StartTime is null) throw new StudioException(400, "'startTime' is required.");
        var zone = await _clock.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(request.SessionTypeId, ct);
        var wall = TimeZoneInfo.ConvertTime(request.StartTime.Value, zone).DateTime;
        var start = SiteClock.Anchor(zone, wall);
        if (start <= _time.GetUtcNow()) throw new StudioException(409, "That session time has already passed.");

        var client = await EnsureClientAsync(user, request, ct);
        var availability = await FindFreeTrainerAsync(zone, request.SessionTypeId, start, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);
        var end = start + length;

        var claim = await ClaimBookingAsync(new StudioBooking
        {
            Key = $"a:{user}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmmZ}", UserName = user,
            Kind = StudioKinds.Appointment, SessionTypeId = request.SessionTypeId, ClientId = client.MindbodyClientId!,
            Reference = Guid.NewGuid().ToString("N"), StartTime = start, EndTime = end,
            StaffId = availability.Staff!.Id, LocationId = availability.Location?.Id,
        }, ct);
        if (claim.Done is not null) return claim.Done;
        var row = claim.Row;

        try
        {
            if (claim.TookOver)
            {
                var already = await FindAppointmentAsync(row.ClientId, start, row.Reference, null, ct);
                if (already?.Id is not null) return await CompleteAsync(row, already.Id.Value, ct);
            }

            Appointment booked;
            try
            {
                booked = await SendAppointmentAsync(row, ct);
            }
            catch (ProviderRefusalException ex)
            {
                // REMEDY 1: the client already holds this appointment (found by our reference): answer with it.
                var found = await FindAppointmentAsync(row.ClientId, start, row.Reference, request.SessionTypeId, ct);
                if (found?.Id is not null)
                {
                    _log.LogWarning("AddAppointment refused ({Code}); the appointment already exists, answering with it.", ex.Code);
                    booked = found;
                }
                else if (IsClientMissing(ex) && await RecoverClientAsync(client, ct))
                {
                    row.ClientId = client.MindbodyClientId!;
                    booked = await SendAppointmentAsync(row, ct);
                }
                else throw;
            }
            catch (UnknownOutcomeException)
            {
                var found = await FindAppointmentAsync(row.ClientId, start, row.Reference, null, ct);
                if (found?.Id is null) throw new StudioException(424, "The studio did not confirm the booking; please try again.");
                booked = found;
            }

            return await CompleteAsync(row, booked.Id!.Value, ct);
        }
        catch (Exception ex) when (ex is StudioException or UnknownOutcomeException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<Appointment> SendAppointmentAsync(StudioBooking row, CancellationToken ct)
    {
        var response = await _gw.WriteAsync(token => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            Body = new AddAppointmentRequest
            {
                ClientId = row.ClientId,
                LocationId = row.LocationId ?? 1,
                SessionTypeId = row.SessionTypeId,
                StaffId = row.StaffId,
                StartDateTime = SiteClock.ForBody(row.StartTime!.Value),
                PartnerExternalId = row.Reference,
                SendEmail = false,
            },
        }, cancellationToken: ct), ct);

        if (response.Appointment?.Id is null)
            throw new StudioException(409, "The studio did not book that session.");
        return response.Appointment;
    }

    private async Task<Availability> FindFreeTrainerAsync(TimeZoneInfo zone, int sessionTypeId, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, _, truncated) = await MindbodyGateway.PageAsync<Availability>(async (limit, offset) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = _clock.ForRequest(day),
                RequestEndDate = _clock.ForRequest(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

        var match = items
            .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null)
            .Select(a => (Item: a, From: SiteClock.FromProvider(zone, a.StartDateTime!.Value),
                To: SiteClock.FromProvider(zone, (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime)!.Value)))
            .Where(a => a.From <= start && start <= a.To)
            .OrderBy(a => a.From)
            .Select(a => a.Item)
            .FirstOrDefault();
        if (match is not null) return match;
        throw new StudioException(409, truncated
            ? "Availability for that session could not be confirmed; try again."
            : "No trainer is free for that session at that time.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, DateTimeOffset start, string reference,
        int? sessionTypeId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, _, _) = await MindbodyGateway.PageAsync<Appointment>(async (limit, offset) =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = _clock.ForRequest(day),
                RequestEndDate = _clock.ForRequest(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        return items.FirstOrDefault(a => !IsCancelled(a) && (a.PartnerExternalId == reference ||
            (sessionTypeId is not null && a.SessionTypeId == sessionTypeId && a.StartDateTime?.DateTime == start.DateTime)));
    }

    private static bool IsCancelled(Appointment a) => a.Status?.Value is "Cancelled" or "LateCancelled";

    // ------------------------------------------------------------------ cancel

    public Task<BookingDto> CancelClassAsync(string user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, bookingId, StudioKinds.Class, ct);

    public Task<BookingDto> CancelAppointmentAsync(string user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, bookingId, StudioKinds.Appointment, ct);

    private async Task<BookingDto> CancelAsync(string user, long bookingId, string kind, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.Kind == kind && b.ProviderId == bookingId && b.UserName == user, ct)
            ?? throw new StudioException(404, "You have no such booking.");

        // Cancelling twice (the app re-sends) is the same answer both times.
        if (row.State == StudioStates.Cancelled) return ToDto(row);
        if (row.State != StudioStates.Booked) throw new StudioException(409, "That booking is still being processed.");

        if (kind == StudioKinds.Class) await CancelClassVisitAsync(row, ct);
        else await CancelAppointmentVisitAsync(row, ct);

        row.State = StudioStates.Cancelled;
        row.UpdatedUtc = _time.GetUtcNow();
        row.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            // another cancel recorded the same outcome first
            _db.Entry(row).State = EntityState.Detached;
        }
        return ToDto(row);
    }

    private async Task CancelClassVisitAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            await _gw.WriteAsync(token => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = row.ClassId!.Value, ClientId = row.ClientId, VisitId = (int)row.ProviderId!.Value, SendEmail = false,
                },
            }, cancellationToken: ct), ct);
        }
        catch (Exception ex) when (ex is ProviderRefusalException or UnknownOutcomeException)
        {
            // REMEDY / SETTLE: if the visit is gone from the client's schedule, the cancellation is done.
            var still = await FindClassVisitAsync(row.ClientId, row.ClassId!.Value, row.StartTime!.Value, ct);
            if (still is not null) throw ex is UnknownOutcomeException
                ? new StudioException(424, "The studio did not confirm the cancellation; please try again.")
                : ex;
        }
    }

    private async Task CancelAppointmentVisitAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            await _gw.WriteAsync(token => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = row.ProviderId!.Value, Execute = "cancel", SendEmail = false },
            }, cancellationToken: ct), ct);
        }
        catch (Exception ex) when (ex is ProviderRefusalException or UnknownOutcomeException)
        {
            // REMEDY / SETTLE: an appointment that is no longer active for this client is cancelled.
            var active = await FindAppointmentAsync(row.ClientId, row.StartTime!.Value, row.Reference, row.SessionTypeId, ct);
            if (active is not null) throw ex is UnknownOutcomeException
                ? new StudioException(424, "The studio did not confirm the cancellation; please try again.")
                : ex;
        }
    }
}
