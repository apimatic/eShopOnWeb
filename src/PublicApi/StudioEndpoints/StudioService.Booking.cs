using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using MindbodyPublicApi.Models;
using R = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public partial class StudioService
{
    /// <summary>A claim still in flight for longer than this is treated as unknown and settled by re-reading Mindbody.</summary>
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The store refusing a second claim: a unique/primary-key violation (SQL Server), which the EF in-memory
    /// provider used in dev and test reports as an ArgumentException instead.
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    // ---------------------------------------------------------------- the studio client record

    /// <summary>
    /// The shopper's studio client, created once from their eShop identity. The claim row (primary key =
    /// user name) is written before Mindbody is called, so a second concurrent or repeated first booking
    /// is refused by the store instead of creating a second client.
    /// </summary>
    private async Task<string> EnsureClientAsync(string username, StudioNewClientRequest? details, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == username, ct);
            if (existing?.Status == StudioClient.Created && existing.MindbodyClientId != null) return existing.MindbodyClientId;

            if (existing == null)
            {
                if (details == null)
                    throw new StudioException(409, "This shopper has no studio profile yet; they must make a first booking themselves.");

                var plan = await PlanNewClientAsync(username, details, ct);
                var claim = new StudioClient { Username = username, Status = StudioClient.Creating };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    // someone else (another device, a retry) holds the claim: look again
                    if (attempt > 40) throw new StudioException(503, "Your studio profile is being created; please retry.");
                    await Task.Delay(250, ct);
                    continue;
                }

                return await CreateClientAsync(claim, plan, ct);
            }

            // a claim exists but the client is not recorded yet
            var age = DateTime.UtcNow - existing.UpdatedAtUtc;
            if (existing.Status == StudioClient.Creating && age < Lease)
            {
                await Task.Delay(300, ct);
                continue;
            }

            var found = await FindClientByEmailAsync(username, ct);
            if (found != null)
            {
                existing.Status = StudioClient.Created;
                existing.MindbodyClientId = found;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                return found;
            }

            // no client exists at the studio: the earlier attempt did not land; release the claim and start over
            _db.StudioClients.Remove(existing);
            await _db.SaveChangesAsync(ct);
        }
    }

    private record NewClientPlan(AddClientRequest Body, string Email, string FirstName, string LastName);

    /// <summary>Checks everything the studio requires of a new client before any claim or write is made.</summary>
    private async Task<NewClientPlan> PlanNewClientAsync(string username, StudioNewClientRequest d, CancellationToken ct)
    {
        var email = (await _users.FindByNameAsync(username))?.Email;
        if (string.IsNullOrWhiteSpace(email)) throw new StudioException(400, "Your account has no e-mail address.");

        var missing = new List<string>();
        void Need(string? value, string name) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need(d.FirstName, "firstName"); Need(d.LastName, "lastName"); Need(d.StreetAddress, "streetAddress");
        Need(d.City, "city"); Need(d.State, "state"); Need(d.PostalCode, "postalCode"); Need(d.MobilePhone, "mobilePhone");
        Need(d.ReferredBy, "referredBy");
        if (d.DateOfBirth == null) missing.Add("dateOfBirth");
        if (d.HomeLocationId == null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "dateOfBirth cannot be in the future.");

        var zone = await SiteZoneAsync(ct);
        var location = (await LocationsAsync(ct)).FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location == null) throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referral = (await ReferralTypesAsync(ct)).FirstOrDefault(x => string.Equals(x, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", await ReferralTypesAsync(ct)) + ".");

        var provided = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["FirstName"] = true, ["LastName"] = true, ["Email"] = true, ["AddressLine1"] = true, ["City"] = true,
            ["State"] = true, ["PostalCode"] = true, ["BirthDate"] = true, ["MobilePhone"] = true, ["ReferredBy"] = true,
            ["HomeLocation"] = true
        };
        var required = await Sdk((token, opts, c) => _client.ClientApi.GetRequiredClientFields(
            new R.ClientApi.GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = token }, opts, c), ct);
        var cannot = (required.RequiredClientFields ?? []).Where(f => !provided.ContainsKey(f)).ToList();
        if (cannot.Count > 0)
            throw new StudioException(422, "The studio requires details we cannot collect yet: " + string.Join(", ", cannot) + ".");

        var body = new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = WallOnWire(zone, d.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue)),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = location.Id }
        };
        return new NewClientPlan(body, email, body.FirstName, body.LastName);
    }

    private async Task<string> CreateClientAsync(StudioClient claim, NewClientPlan plan, CancellationToken ct)
    {
        string? id = null;
        try
        {
            var r = await Sdk((token, opts, c) => _client.ClientApi.AddClient(
                new R.ClientApi.AddClientOperationRequest { SiteId = SiteId, Authorization = token, Body = plan.Body }, opts, c), ct, write: true);
            id = r.Client?.Id;
        }
        catch (StudioOutcomeUnknownException)
        {
            // the connection failed after Mindbody may have acted: look the client up before answering
            id = await FindClientByEmailAsync(claim.Username, ct, plan);
            if (id == null)
            {
                claim.Status = StudioClient.Unknown;
                claim.UpdatedAtUtc = DateTime.UtcNow;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new StudioException(503, "We could not confirm your studio profile yet; please retry.");
            }
        }
        catch (StudioException ex)
        {
            // refused: release the claim so the shopper can correct the details and try again
            _db.StudioClients.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            if (ex.StatusCode == 400 && (ex.Message.Contains("already", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase)))
                throw new StudioException(409, "A studio profile with these details already exists; please contact the front desk.", ex);
            throw;
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            claim.Status = StudioClient.Unknown;
            claim.UpdatedAtUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new StudioException(503, "We could not confirm your studio profile yet; please retry.");
        }

        claim.Status = StudioClient.Created;
        claim.MindbodyClientId = id;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return id;
    }

    /// <summary>Looks for the client this app created for the shopper (same e-mail and name).</summary>
    private async Task<string?> FindClientByEmailAsync(string username, CancellationToken ct, NewClientPlan? plan = null)
    {
        var email = plan?.Email ?? (await _users.FindByNameAsync(username))?.Email;
        if (string.IsNullOrWhiteSpace(email)) return null;

        var r = await Sdk((token, opts, c) => _client.ClientApi.GetClients(new R.ClientApi.GetClientsOperationRequest
        {
            SiteId = SiteId, Authorization = token, RequestSearchText = email, RequestLimit = PageSize
        }, opts, c), ct);

        var matches = (r.Clients ?? []).Where(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
            (plan == null || (string.Equals(c.FirstName, plan.FirstName, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(c.LastName, plan.LastName, StringComparison.OrdinalIgnoreCase)))).ToList();
        return matches.Count == 1 ? matches[0].Id : null;
    }

    // ---------------------------------------------------------------- claims on a booking

    /// <summary>
    /// Takes the claim for a place: claim -> SDK call -> record. The row's primary key refuses a second claim.
    /// Returns the row to work on, or the earlier success when the same booking was already made.
    /// </summary>
    private async Task<(StudioBooking Row, bool AlreadyBooked)> AcquireAsync(StudioBooking fresh,
        Func<StudioBooking, CancellationToken, Task<bool?>> isBookedAtStudio, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.StudioBookings.Add(fresh);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (fresh, false);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
        }

        while (true)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == fresh.Username && b.BookingKey == fresh.BookingKey, ct);
            if (row == null) // released in the meantime: try to claim again
            {
                _db.StudioBookings.Add(fresh);
                try { await _db.SaveChangesAsync(ct); return (fresh, false); }
                catch (Exception ex) when (IsDuplicateKey(ex)) { _db.ChangeTracker.Clear(); continue; }
            }

            switch (row.Status)
            {
                case StudioBooking.Booked:
                    return (row, true);

                case StudioBooking.Cancelled:
                    // a deliberate re-booking of a place that was cancelled: re-open the row
                    row.MindbodyClientId = fresh.MindbodyClientId;
                    row.StaffId = fresh.StaffId;
                    row.LocationId = fresh.LocationId;
                    row.StartLocal = fresh.StartLocal;
                    row.EndLocal = fresh.EndLocal;
                    if (await TryTransitionAsync(row, StudioBooking.Claimed, ct)) return (row, false);
                    break;

                default: // Claimed / Cancelling / Unknown
                    if (row.Status != StudioBooking.Unknown && DateTime.UtcNow - row.UpdatedAtUtc < Lease)
                    {
                        await Task.Delay(300, ct); // someone else is working on it; wait for the outcome
                        break;
                    }

                    var booked = await isBookedAtStudio(row, ct);
                    if (booked == null) throw new StudioException(503, "The earlier request is still being settled; please retry.");
                    await TryTransitionAsync(row, booked.Value ? StudioBooking.Booked : StudioBooking.Cancelled, ct);
                    break;
            }
        }
    }

    /// <summary>Moves a row to a new status only if nobody else changed it meanwhile (compare-and-set on Version).</summary>
    private async Task<bool> TryTransitionAsync(StudioBooking row, string status, CancellationToken ct)
    {
        row.Status = status;
        row.Version++;
        row.UpdatedAtUtc = DateTime.UtcNow;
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

    /// <summary>Records the outcome on a row this request holds; not cancellable so the outcome is always written.</summary>
    private async Task SetStatusAsync(StudioBooking row, string status)
    {
        row.Status = status;
        row.Version++;
        row.UpdatedAtUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // someone settled it after our lease ran out; their outcome stands
            _db.ChangeTracker.Clear();
            _logger.LogWarning("Booking {BookingId} was settled by another request", row.BookingId);
        }
    }

    // ---------------------------------------------------------------- feature 3a / 6: class bookings

    public Task<StudioBookingDto> BookClassAsync(string username, int classId, StudioNewClientRequest? details, bool byStaff, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var now = StudioNow(zone);

            // the app sends a request again when it gets no answer: a booking already made is answered as the first time
            var earlier = await AlreadyBookedAsync(username, $"class:{classId}", zone, ct);
            if (earlier != null) return earlier;

            // an existing studio client is needed for the eligibility check; a first-time client is checked without one
            var known = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username, ct);
            var knownClientId = known?.Status == StudioClient.Created ? known.MindbodyClientId : null;
            if (byStaff && knownClientId == null)
                throw new StudioException(409, "This shopper has no studio profile yet; they must make a first booking themselves.");

            var cls = await FindClassAsync(classId, knownClientId, now, ct);
            var start = cls.StartDateTime!.Value.DateTime;
            var end = cls.EndDateTime!.Value.DateTime;
            if (end <= now) throw new StudioException(409, "That class has already ended.");
            if (!byStaff)
            {
                if (cls.Active != true || cls.IsCanceled == true || cls.ClassDescription?.Active == false)
                    throw new StudioException(404, "That class is not open for booking.");
                if (cls.IsAvailable == false)
                    throw new StudioException(409, "That class is not available for you to book (it may be full or already booked).");
            }
            else if (cls.IsCanceled == true)
            {
                throw new StudioException(409, "That class is cancelled.");
            }

            var clientId = knownClientId ?? await EnsureClientAsync(username, details, ct);

            var fresh = new StudioBooking
            {
                Username = username,
                BookingKey = $"class:{classId}",
                BookingId = Guid.NewGuid(),
                Kind = StudioBooking.KindClass,
                MindbodyClientId = clientId,
                ClassId = classId,
                LocationId = cls.Location?.Id,
                StartLocal = start,
                EndLocal = end
            };

            var (row, already) = await AcquireAsync(fresh, ClassBookedAtStudioAsync, ct);
            if (already) return ToDto(row, zone);

            try
            {
                var r = await Sdk((token, opts, c) => _client.ClassApi.AddClientToClass(new R.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false }
                }, opts, c), ct, write: true);
                row.VisitId = r.Visit?.Id;
            }
            catch (StudioOutcomeUnknownException)
            {
                // the connection failed after Mindbody may have acted: settle it here from the client's schedule
                await SetStatusAsync(row, StudioBooking.Unknown);
                var booked = await ClassBookedAtStudioAsync(row, CancellationToken.None);
                if (booked != true)
                {
                    if (booked == false) await SetStatusAsync(row, StudioBooking.Cancelled);
                    throw new StudioException(503, "The booking could not be confirmed; please retry.");
                }
            }
            catch (StudioException)
            {
                await SetStatusAsync(row, StudioBooking.Cancelled); // refused: release the claim
                throw;
            }

            await SetStatusAsync(row, StudioBooking.Booked);
            return ToDto(row, zone);
        }, requestAborted);

    private async Task<StudioBookingDto?> AlreadyBookedAsync(string username, string key, TimeZoneInfo zone, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Username == username && b.BookingKey == key, ct);
        return row?.Status == StudioBooking.Booked ? ToDto(row, zone) : null;
    }

    private async Task<Class> FindClassAsync(int classId, string? clientId, DateTime studioNow, CancellationToken ct)
    {
        var zone = await SiteZoneAsync(ct);
        var day = DateOnly.FromDateTime(studioNow);
        var r = await Sdk((token, opts, c) => _client.ClassApi.GetClasses(new R.ClassApi.GetClassesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestClientId = clientId,
            RequestSchedulingWindow = true,
            RequestStartDateTime = Day(zone, day.AddDays(-1)),
            RequestEndDateTime = Day(zone, day.AddDays(400)),
            RequestLimit = PageSize
        }, opts, c), ct);

        var cls = (r.Classes ?? []).FirstOrDefault(k => k.Id == classId);
        if (cls?.StartDateTime == null || cls.EndDateTime == null)
            throw new StudioException(404, $"Class {classId} is not in the timetable.");
        return cls;
    }

    /// <summary>Is the shopper on that class according to Mindbody? (null when it cannot be told)</summary>
    private async Task<bool?> ClassBookedAtStudioAsync(StudioBooking row, CancellationToken ct)
    {
        var zone = await SiteZoneAsync(ct);
        var day = DateOnly.FromDateTime(row.StartLocal);
        var r = await Sdk((token, opts, c) => _client.ClientApi.GetClientSchedule(new R.ClientApi.GetClientScheduleOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestClientId = row.MindbodyClientId,
            RequestStartDate = Day(zone, day.AddDays(-1)),
            RequestEndDate = Day(zone, day.AddDays(1)),
            RequestLimit = PageSize
        }, opts, c), ct);

        var visits = r.Visits ?? [];
        if (r.PaginationResponse?.TotalResults is int total && total > visits.Count) return null;
        var visit = visits.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true);
        if (visit != null) row.VisitId = visit.Id;
        return visit != null;
    }

    // ---------------------------------------------------------------- feature 3b: appointment bookings

    public Task<StudioBookingDto> BookAppointmentAsync(string username, int sessionTypeId, DateTimeOffset startTime,
        long? staffId, int? locationId, StudioNewClientRequest details, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var now = StudioNow(zone);
            var wall = TimeZoneInfo.ConvertTime(startTime, zone).DateTime;
            if (wall.Second != 0 || wall.Millisecond != 0) throw new StudioException(400, "startTime must fall on a whole minute.");

            var earlier = await AlreadyBookedAsync(username, $"appt:{sessionTypeId}:{wall:yyyyMMddHHmm}", zone, ct);
            if (earlier != null) return earlier;
            if (wall <= now) throw new StudioException(409, "That time has already passed.");

            var type = await AppointmentTypeAsync(sessionTypeId, ct);
            var length = SessionLength(type);
            if (type.ResourceRequired == true)
                throw new StudioException(422, "That session type needs a resource we cannot choose yet.");
            var grid = await GridAsync(sessionTypeId, ct);
            if (!grid.Contains(TimeOnly.FromDateTime(wall)))
                throw new StudioException(409, "That is not a time a session of this type can start.");

            var slot = await FindAvailabilityAsync(sessionTypeId, wall, staffId, locationId, ct);

            var clientId = await EnsureClientAsync(username, details, ct);
            var end = wall.AddMinutes(length);
            var fresh = new StudioBooking
            {
                Username = username,
                BookingKey = $"appt:{sessionTypeId}:{wall:yyyyMMddHHmm}",
                BookingId = Guid.NewGuid(),
                Kind = StudioBooking.KindAppointment,
                MindbodyClientId = clientId,
                SessionTypeId = sessionTypeId,
                StaffId = slot.StaffId,
                LocationId = slot.LocationId,
                StartLocal = wall,
                EndLocal = end
            };

            var (row, already) = await AcquireAsync(fresh, AppointmentBookedAtStudioAsync, ct);
            if (already) return ToDto(row, zone);

            try
            {
                var r = await Sdk((token, opts, c) => _client.AppointmentApi.AddAppointment(new R.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = slot.LocationId,
                        SessionTypeId = sessionTypeId,
                        StaffId = slot.StaffId,
                        StaffRequested = staffId != null,
                        StartDateTime = WallOnWire(zone, wall),
                        EndDateTime = WallOnWire(zone, end),
                        PartnerExternalId = row.BookingId.ToString("N"),
                        SendEmail = false
                    }
                }, opts, c), ct, write: true);
                row.AppointmentId = r.Appointment?.Id;
            }
            catch (StudioOutcomeUnknownException)
            {
                await SetStatusAsync(row, StudioBooking.Unknown);
                var booked = await AppointmentBookedAtStudioAsync(row, CancellationToken.None);
                if (booked != true)
                {
                    if (booked == false) await SetStatusAsync(row, StudioBooking.Cancelled);
                    throw new StudioException(503, "The booking could not be confirmed; please retry.");
                }
            }
            catch (StudioException)
            {
                await SetStatusAsync(row, StudioBooking.Cancelled);
                throw;
            }

            if (row.AppointmentId == null)
            {
                await SetStatusAsync(row, StudioBooking.Unknown);
                throw new StudioException(503, "The booking could not be confirmed; please retry.");
            }

            await SetStatusAsync(row, StudioBooking.Booked);
            return ToDto(row, zone);
        }, requestAborted);

    private record Slot(long StaffId, int LocationId);

    /// <summary>The trainer and location that can take a session starting at that studio wall-clock time.</summary>
    private async Task<Slot> FindAvailabilityAsync(int sessionTypeId, DateTime wall, long? staffId, int? locationId, CancellationToken ct)
    {
        var zone = await SiteZoneAsync(ct);
        var day = DateOnly.FromDateTime(wall);
        var found = new List<Slot>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw new StudioException(503, "Availability could not be confirmed; please narrow the request.");
            var offset = page * PageSize;
            var r = await Sdk((token, opts, c) => _client.AppointmentApi.GetBookableItems(new R.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = Day(zone, day),
                RequestEndDate = Day(zone, day),
                RequestStaffIds = staffId != null ? [staffId.Value] : null,
                RequestLocationIds = locationId != null ? [locationId.Value] : null,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, opts, c), ct);

            var items = r.Availabilities ?? [];
            foreach (var a in items)
            {
                if (a.StartDateTime is null || a.Staff?.Id is not long sid || a.Location?.Id is not int lid) continue;
                var lastStart = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime;
                if (lastStart == null) continue;
                if (a.StartDateTime.Value.DateTime <= wall && wall <= lastStart.Value) found.Add(new Slot(sid, lid));
            }

            if (items.Count == 0 || LastPage(r.PaginationResponse, offset, items.Count)) break;
        }

        if (found.Count == 0) throw new StudioException(409, "No trainer is available at that time.");
        // several trainers: take the lowest id so that a repeated request always picks the same one
        return found.OrderBy(s => s.StaffId).First();
    }

    private async Task<bool?> AppointmentBookedAtStudioAsync(StudioBooking row, CancellationToken ct)
    {
        var zone = await SiteZoneAsync(ct);
        var day = DateOnly.FromDateTime(row.StartLocal);
        var r = await Sdk((token, opts, c) => _client.AppointmentApi.GetStaffAppointments(new R.AppointmentApi.GetStaffAppointmentsOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestClientId = row.MindbodyClientId,
            RequestStartDate = Day(zone, day.AddDays(-1)),
            RequestEndDate = Day(zone, day.AddDays(1)),
            RequestLimit = PageSize
        }, opts, c), ct);

        var list = r.Appointments ?? [];
        if (r.PaginationResponse?.TotalResults is int total && total > list.Count) return null;
        var mine = list.FirstOrDefault(a => a.PartnerExternalId == row.BookingId.ToString("N") && !IsCancelled(a));
        if (mine != null) row.AppointmentId = mine.Id;
        return mine != null;
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status != null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"));

    // ---------------------------------------------------------------- feature 4: cancel

    public Task<StudioBookingDto> CancelAsync(string username, Guid bookingId, string kind, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            _db.ChangeTracker.Clear();
            // another shopper's booking is answered exactly like an unknown one
            var found = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.BookingId == bookingId && b.Username == username && b.Kind == kind, ct);
            if (found == null) throw new StudioException(404, "Booking not found.");

            Func<StudioBooking, CancellationToken, Task<bool?>> isBooked =
                kind == StudioBooking.KindClass ? ClassBookedAtStudioAsync : AppointmentBookedAtStudioAsync;

            StudioBooking row;
            while (true)
            {
                _db.ChangeTracker.Clear();
                row = await _db.StudioBookings.FirstAsync(b => b.Username == found.Username && b.BookingKey == found.BookingKey, ct);
                if (row.Status == StudioBooking.Cancelled) return ToDto(row, zone);

                if (row.Status == StudioBooking.Booked)
                {
                    if (row.StartLocal <= StudioNow(zone))
                        throw new StudioException(409, "That booking has already started and can no longer be cancelled.");
                    if (await TryTransitionAsync(row, StudioBooking.Cancelling, ct)) break;
                    continue;
                }

                if (row.Status != StudioBooking.Unknown && DateTime.UtcNow - row.UpdatedAtUtc < Lease)
                {
                    await Task.Delay(300, ct);
                    continue;
                }

                var booked = await isBooked(row, ct);
                if (booked == null) throw new StudioException(503, "The earlier request is still being settled; please retry.");
                await TryTransitionAsync(row, booked.Value ? StudioBooking.Booked : StudioBooking.Cancelled, ct);
            }

            try
            {
                if (kind == StudioBooking.KindClass)
                {
                    await Sdk((token, opts, c) => _client.ClassApi.RemoveClientFromClass(new R.ClassApi.RemoveClientFromClassOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId, SendEmail = false
                        }
                    }, opts, c), ct, write: true);
                }
                else
                {
                    if (row.AppointmentId == null) throw new StudioException(503, "The booking cannot be cancelled yet; please retry.");
                    await Sdk((token, opts, c) => _client.AppointmentApi.UpdateAppointment(new R.AppointmentApi.UpdateAppointmentOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = row.AppointmentId.Value, Execute = "cancel", SendEmail = false }
                    }, opts, c), ct, write: true);
                }
            }
            catch (StudioOutcomeUnknownException)
            {
                var booked = await isBooked(row, CancellationToken.None);
                if (booked == false)
                {
                    await SetStatusAsync(row, StudioBooking.Cancelled);
                    return ToDto(row, zone);
                }

                await SetStatusAsync(row, booked == true ? StudioBooking.Booked : StudioBooking.Unknown);
                throw new StudioException(503, "The cancellation could not be confirmed; please retry.");
            }
            catch (StudioException)
            {
                await SetStatusAsync(row, StudioBooking.Booked); // refused: the booking stands
                throw;
            }

            await SetStatusAsync(row, StudioBooking.Cancelled);
            return ToDto(row, zone);
        }, requestAborted);

    private static StudioBookingDto ToDto(StudioBooking row, TimeZoneInfo zone) => new(Guid.NewGuid())
    {
        BookingId = row.BookingId,
        Kind = row.Kind,
        Status = row.Status.ToLowerInvariant(),
        ClassId = row.ClassId,
        SessionTypeId = row.SessionTypeId,
        StartTime = AtStudio(zone, row.StartLocal),
        EndTime = AtStudio(zone, row.EndLocal)
    };
}
