using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using AppointmentStatus = MindbodyPublicApi.Models.Enums.Status;
using SessionTypeKind = MindbodyPublicApi.Models.Enums.Type1;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features: classes, session times, booking, cancelling, trainers.</summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 5;
    private const int MaxSpanDays = 366;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan LookupWindow = TimeSpan.FromDays(365);

    private readonly MindbodyGateway _mb;
    private readonly StudioClaims _claims;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, StudioClaims claims, ILogger<StudioService> logger)
    {
        _mb = gateway;
        _claims = claims;
        _logger = logger;
    }

    /// <summary>One total budget for the whole request, shared by every provider call and every wait inside it.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw StudioException.Upstream("studio_timeout", "The studio system did not answer in time; send the request again.");
        }
    }

    // ===== 1. classes =======================================================================================

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var today = SiteTime.Today(_mb.UtcNow, zone);
        var fromDate = ParseDate(from, "from") ?? today;
        var toDate = ParseDate(to, "to") ?? (from is null ? today.AddDays(7) : fromDate.AddDays(7));
        if (to is null && from is not null) toDate = fromDate.AddDays(7);
        ValidateRange(fromDate, toDate);

        var (items, truncated, total) = await PageAsync("GetClasses", (limit, offset) => _mb.ReadAsync("GetClasses", async (token, ro) =>
        {
            var r = await _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = SiteTime.MidnightInstant(fromDate, zone),
                RequestEndDateTime = SiteTime.MidnightInstant(toDate, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, ct);
            return (r.Classes, r.PaginationResponse);
        }, ct));

        var nowWall = SiteTime.Wall(TimeZoneInfo.ConvertTime(_mb.UtcNow, zone));
        var classes = items
            .Where(c => IsAttendable(c, nowWall))
            .Where(c => c.StartDateTime is not null && DateOnly.FromDateTime(SiteTime.Wall(c.StartDateTime.Value)) >= fromDate
                        && DateOnly.FromDateTime(SiteTime.Wall(c.StartDateTime.Value)) <= toDate)
            .OrderBy(c => c.StartDateTime)
            .Select(c => ToDto(c, zone))
            .ToList();

        return new StudioClassListResponse(fromDate.ToString("yyyy-MM-dd"), toDate.ToString("yyyy-MM-dd"), classes, truncated, total);
    }

    /// <summary>A class a shopper can sign up to online: running, shown to clients, not over, with an online place left.</summary>
    private static bool IsAttendable(Class c, DateTime nowWall)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active != true) return false;
        if (SiteTime.Wall(c.StartDateTime.Value) <= nowWall) return false;
        if (c.MaxCapacity is > 0 && (c.TotalBooked ?? 0) >= c.MaxCapacity) return false;
        // WebCapacity is the number of places that can be taken online (the mobile app is online).
        if (c.WebCapacity is not > 0 || (c.WebBooked ?? 0) >= c.WebCapacity) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value, c.ClassDescription?.Name,
        SiteTime.Iso(SiteTime.Wall(c.StartDateTime!.Value), zone), SiteTime.Iso(SiteTime.Wall(c.EndDateTime!.Value), zone),
        c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName,
        c.WebCapacity is > 0 ? c.WebCapacity - (c.WebBooked ?? 0) : null);

    // ===== 2. session times =================================================================================

    public async Task<StudioSlotsResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("session_type_required", "sessionTypeId is required.");
        var fromDate = ParseDate(from, "from") ?? throw StudioException.BadRequest("from_required", "from is required (yyyy-MM-dd).");
        var toDate = ParseDate(to, "to") ?? throw StudioException.BadRequest("to_required", "to is required (yyyy-MM-dd).");
        ValidateRange(fromDate, toDate);

        var zone = await _mb.GetZoneAsync(ct);
        var type = await GetAppointmentSessionTypeAsync(sessionTypeId.Value, ct);

        var response = await _mb.ReadAsync("GetActiveSessionTimes", (token, ro) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId.Value],
            }, ro, ct), ct);

        // The per-type collection is the complete set; the merged list is paged.
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes ?? [];
        var times = new List<TimeOnly>();
        foreach (var text in raw)
        {
            if (TryParseTimeOfDay(text, out var t)) times.Add(t);
            else _logger.LogWarning("Ignoring unreadable session time '{Value}'", text);
        }
        times = times.Distinct().OrderBy(t => t).ToList();

        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);
        var slots = new List<StudioSlotDto>();
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var start = day.ToDateTime(t);
                if (zone.IsInvalidTime(start)) continue; // does not exist on a spring-forward day
                slots.Add(new StudioSlotDto(SiteTime.Iso(start, zone), SiteTime.Iso(start + length, zone)));
            }
        }
        return new StudioSlotsResponse(sessionTypeId.Value, fromDate.ToString("yyyy-MM-dd"), toDate.ToString("yyyy-MM-dd"), slots);
    }

    private static bool TryParseTimeOfDay(string? text, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
        {
            time = TimeOnly.FromTimeSpan(ts);
            return true;
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            time = TimeOnly.FromDateTime(dt);
            return true;
        }
        return false;
    }

    private async Task<SessionType> GetAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync("GetSessionTypes", (limit, offset) => _mb.ReadAsync("GetSessionTypes", async (token, ro) =>
        {
            var r = await _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, ro, ct);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct));

        var found = items.FirstOrDefault(s => s.Id == id);
        if (found is null)
        {
            throw truncated
                ? StudioException.Unprocessable("session_type_unverifiable", "The session type could not be confirmed against the studio's list.")
                : StudioException.NotFound("session_type_not_found", $"The studio has no session type {id}.");
        }
        if (found.Type != SessionTypeKind.Appointment)
        {
            throw StudioException.Unprocessable("not_an_appointment_type", $"Session type {id} is not a one-to-one session type.");
        }
        return found;
    }

    // ===== 5. trainers ======================================================================================

    public async Task<StudioTrainersResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (items, truncated, total) = await PageAsync("GetStaff", (limit, offset) => _mb.ReadAsync("GetStaff", async (token, ro) =>
        {
            var r = await _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, ro, ct);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct));

        var trainers = items
            .Where(s => s.Id is not null && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new StudioTrainerDto(
                s.Id!.Value, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Bio, s.ImageUrl,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new StudioTrainersResponse(trainers, truncated, total);
    }

    // ===== studio client (once per eShop identity) =========================================================

    public static string Normalize(string user) => user.Trim().ToLowerInvariant();

    private static string ClientClaimKey(string norm) => "client|" + norm;

    public async Task<string?> FindClientIdAsync(string user, CancellationToken ct) =>
        (await _claims.FindSettledAsync(ClientClaimKey(Normalize(user)), ct))?.Result;

    private async Task<string> EnsureClientAsync(string user, FirstBookingDetails? details, CancellationToken ct)
    {
        var norm = Normalize(user);
        var existing = await FindClientIdAsync(user, ct);
        if (existing is not null) return existing;

        var d = ValidateDetails(user, details);
        var home = await ValidateAgainstStudioAsync(d, ct);

        var outcome = await _claims.RunAsync(ClientClaimKey(norm), "client", norm,
            work: async wct =>
            {
                try
                {
                    var created = await _mb.WriteAsync("AddClient", (token, ro) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = d.FirstName,
                            LastName = d.LastName,
                            Email = user.Trim(),
                            AddressLine1 = d.Street,
                            City = d.City,
                            State = d.State,
                            PostalCode = d.PostalCode,
                            // Noon UTC keeps the calendar date in every site time zone, whichever way the API reads it.
                            BirthDate = new DateTimeOffset(d.BirthDate.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
                            MobilePhone = d.Mobile,
                            ReferredBy = d.ReferredBy,
                            HomeLocation = new Location { Id = home },
                        },
                    }, ro, wct), wct);

                    var id = created.Client?.Id;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        var again = await ReadClientAsync(d, user, wct);
                        return again ?? throw StudioException.Upstream("studio_client_missing", "The studio system did not return the new client.");
                    }
                    return new StudioClaims.Outcome(id, null);
                }
                catch (StudioException ex) when (ex.StatusCode == 422)
                {
                    // The provider refuses a duplicate because the client already exists: that is what we wanted.
                    var found = await ReadClientAsync(d, user, wct);
                    if (found is not null) return found;
                    throw;
                }
            },
            settle: sct => ReadClientAsync(d, user, sct),
            stillValid: null, ct);

        return outcome.Result;
    }

    private async Task<StudioClaims.Outcome?> ReadClientAsync(ValidDetails d, string user, CancellationToken ct)
    {
        var email = user.Trim();
        var dup = await _mb.ReadAsync("GetClientDuplicates", (token, ro) => _mb.Client.ClientApi.GetClientDuplicates(
            new GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token,
                RequestFirstName = d.FirstName, RequestLastName = d.LastName, RequestEmail = email,
            }, ro, ct), ct);
        var match = dup.ClientDuplicates?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id)
            && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return new StudioClaims.Outcome(match.Id!, null);

        var search = await _mb.ReadAsync("GetClients", (token, ro) => _mb.Client.ClientApi.GetClients(
            new GetClientsOperationRequest { SiteId = _mb.SiteId, Authorization = token, RequestSearchText = email }, ro, ct), ct);
        var hit = search.Clients?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id)
            && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
        return hit is null ? null : new StudioClaims.Outcome(hit.Id!, null);
    }

    private sealed record ValidDetails(
        string FirstName, string LastName, int HomeLocation, string Street, string City, string State, string PostalCode,
        DateOnly BirthDate, string Mobile, string ReferredBy);

    private static ValidDetails ValidateDetails(string user, FirstBookingDetails? d)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need("firstName", d?.FirstName);
        Need("lastName", d?.LastName);
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        Need("streetAddress", d?.StreetAddress);
        Need("city", d?.City);
        Need("state", d?.State);
        Need("postalCode", d?.PostalCode);
        Need("dateOfBirth", d?.DateOfBirth);
        Need("mobilePhone", d?.MobilePhone);
        Need("howHeard", d?.HowHeard);
        if (missing.Count > 0)
        {
            throw StudioException.BadRequest("first_booking_details_required",
                "A first booking needs these details to create the studio client: " + string.Join(", ", missing) + ".");
        }

        if (!DateOnly.TryParseExact(d!.DateOfBirth!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob > DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw StudioException.BadRequest("invalid_date_of_birth", "dateOfBirth must be a past date in the form yyyy-MM-dd.");
        }

        if (!MailAddress.TryCreate(user.Trim(), out var mail) || mail.Address != user.Trim())
        {
            throw StudioException.Unprocessable("email_required",
                "The studio needs an e-mail address for every client and the eShop user name is not one.");
        }

        return new ValidDetails(d.FirstName!.Trim(), d.LastName!.Trim(), d.HomeLocationId!.Value, d.StreetAddress!.Trim(), d.City!.Trim(),
            d.State!.Trim(), d.PostalCode!.Trim(), dob, d.MobilePhone!.Trim(), d.HowHeard!.Trim());
    }

    private static readonly HashSet<string> CarriedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone",
        "ReferredBy", "HomeLocation", "HomeLocationId",
    };

    /// <summary>Checks the chosen location and referral type against what the studio offers, and that we carry what it requires.</summary>
    private async Task<int> ValidateAgainstStudioAsync(ValidDetails d, CancellationToken ct)
    {
        var (locations, locTruncated, _) = await PageAsync("GetLocations", (limit, offset) => _mb.ReadAsync("GetLocations", async (token, ro) =>
        {
            var r = await _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, ro, ct);
            return (r.Locations, r.PaginationResponse);
        }, ct));
        if (!locations.Any(l => l.Id == d.HomeLocation))
        {
            throw locTruncated
                ? StudioException.Unprocessable("location_unverifiable", "The home location could not be confirmed against the studio's list.")
                : StudioException.Unprocessable("unknown_location", $"The studio has no location {d.HomeLocation}.");
        }

        var referral = await _mb.ReadAsync("GetClientReferralTypes", (token, ro) => _mb.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _mb.SiteId, Authorization = token }, ro, ct), ct);
        if (referral.ReferralTypes is { Count: > 0 } types
            && !types.Any(t => string.Equals(t, d.ReferredBy, StringComparison.OrdinalIgnoreCase)))
        {
            throw StudioException.Unprocessable("unknown_referral_type",
                "howHeard must be one of: " + string.Join(", ", types) + ".");
        }

        var required = await _mb.ReadAsync("GetRequiredClientFields", (token, ro) => _mb.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _mb.SiteId, Authorization = token }, ro, ct), ct);
        var unsupported = (required.RequiredClientFields ?? []).Where(f => !CarriedFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
        {
            throw StudioException.Unprocessable("client_field_unsupported",
                "The studio also requires: " + string.Join(", ", unsupported) + ", which this app does not collect.");
        }
        return d.HomeLocation;
    }

    // ===== 3. book a class (shopper and front desk share the claim) =======================================

    public async Task<StudioBookingResponse> BookClassAsync(string user, BookClassRequest request, CancellationToken ct)
    {
        if (request.ClassId is null) throw StudioException.BadRequest("class_required", "classId is required.");
        var clientId = await EnsureClientAsync(user, request, ct);
        return await BookClassForClientAsync(Normalize(user), clientId, request.ClassId.Value, adminOverride: false, ct);
    }

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("shopper_required", "shopper is required.");
        if (request.ClassId is null) throw StudioException.BadRequest("class_required", "classId is required.");
        var clientId = await FindClientIdAsync(request.Shopper, ct)
            ?? throw StudioException.Unprocessable("shopper_not_a_client",
                "That shopper is not a studio client yet; they become one with their first booking.");
        return await BookClassForClientAsync(Normalize(request.Shopper), clientId, request.ClassId.Value, adminOverride: true, ct);
    }

    private async Task<StudioBookingResponse> BookClassForClientAsync(string norm, string clientId, int classId, bool adminOverride, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var key = $"class|{norm}|{classId}";

        // The same request again answers with the same booking, as long as it still exists at the studio.
        var settled = await _claims.FindSettledAsync(key, ct);
        if (settled is not null && await ClassVisitExistsAsync(clientId, settled, ct))
        {
            return ReadBooking(settled.Data, settled.Result);
        }

        var cls = await GetClassAsync(classId, ct);
        var nowWall = SiteTime.Wall(TimeZoneInfo.ConvertTime(_mb.UtcNow, zone));
        var alreadyBooked = await FindClassVisitAsync(clientId, classId, cls, new StudioBookingResponse("class", 0, classId, null, null, "", ""), ct) is not null;
        if (alreadyBooked)
        {
            // booked already (another channel, or a claim we lost): the class being full of this very client is no reason to refuse
        }
        else if (adminOverride)
        {
            if (cls.IsCanceled == true) throw StudioException.Unprocessable("class_cancelled", "That class has been cancelled.");
            if (cls.MaxCapacity is > 0 && (cls.TotalBooked ?? 0) >= cls.MaxCapacity)
                throw StudioException.Unprocessable("class_full", "That class is full.");
        }
        else if (!IsAttendable(cls, nowWall))
        {
            throw StudioException.Unprocessable("class_not_bookable", "That class cannot be booked online (cancelled, over, full or not open for online sign-up).");
        }

        var snapshot = new StudioBookingResponse("class", 0, classId, null, cls.Location?.Id,
            SiteTime.Iso(SiteTime.Wall(cls.StartDateTime!.Value), zone), SiteTime.Iso(SiteTime.Wall(cls.EndDateTime!.Value), zone));

        var outcome = await _claims.RunAsync(key, "class", norm,
            work: async wct =>
            {
                // booked already (another channel, or a claim we lost): that booking is the answer, never a second one
                var already = await FindClassVisitAsync(clientId, classId, cls, snapshot, wct);
                if (already is not null) return already;
                try
                {
                    var added = await _mb.WriteAsync("AddClientToClass", (token, ro) => _mb.Client.ClassApi.AddClientToClass(
                        new AddClientToClassOperationRequest
                        {
                            SiteId = _mb.SiteId,
                            Authorization = token,
                            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, Waitlist = false },
                        }, ro, wct), wct);
                    var visit = added.Visit;
                    if (visit?.Id is null || visit.WaitlistEntryId is not null)
                    {
                        throw StudioException.Unprocessable("class_not_booked", "The studio put the client on a waiting list instead of booking a place.");
                    }
                    return Pack(snapshot, visit.Id.Value);
                }
                catch (StudioException ex) when (ex.StatusCode == 422)
                {
                    // Already booked (a repeat the provider recognised): the booking exists, answer with it.
                    var found = await FindClassVisitAsync(clientId, classId, cls, snapshot, wct);
                    if (found is not null) return found;
                    throw;
                }
            },
            settle: sct => FindClassVisitAsync(clientId, classId, cls, snapshot, sct),
            stillValid: (c, vct) => ClassVisitExistsAsync(clientId, c, vct), ct);

        return ReadBooking(outcome.Data, outcome.Result);
    }

    private static StudioClaims.Outcome Pack(StudioBookingResponse snapshot, long bookingId)
    {
        var full = snapshot with { BookingId = bookingId };
        return new StudioClaims.Outcome(bookingId.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(full));
    }

    private static StudioBookingResponse ReadBooking(string? data, string? result)
    {
        var parsed = data is null ? null : JsonSerializer.Deserialize<StudioBookingResponse>(data);
        return parsed ?? throw StudioException.Upstream("studio_booking_unreadable", "The booking record could not be read.");
    }

    private async Task<Class> GetClassAsync(int classId, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var today = SiteTime.Today(_mb.UtcNow, zone);
        var r = await _mb.ReadAsync("GetClasses", (token, ro) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = SiteTime.MidnightInstant(today.AddDays(-1), zone),
            RequestEndDateTime = SiteTime.MidnightInstant(today.AddDays(MaxSpanDays + 1), zone),
        }, ro, ct), ct);
        var cls = r.Classes?.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null || cls.EndDateTime is null)
        {
            throw StudioException.NotFound("class_not_found", $"The timetable has no class {classId}.");
        }
        return cls;
    }

    private async Task<List<Visit>> GetVisitsAsync(string clientId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync("GetClientVisits", (limit, offset) => _mb.ReadAsync("GetClientVisits", async (token, ro) =>
        {
            var r = await _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteTime.MidnightInstant(from, zone),
                RequestEndDate = SiteTime.MidnightInstant(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, ct);
            return (r.Visits, r.PaginationResponse);
        }, ct));
        _lastVisitsTruncated = truncated;
        return items;
    }

    // not thread-safe by design: the service is scoped to one request
    private bool _lastVisitsTruncated;

    private async Task<StudioClaims.Outcome?> FindClassVisitAsync(string clientId, int classId, Class cls, StudioBookingResponse snapshot, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var day = DateOnly.FromDateTime(SiteTime.Wall(cls.StartDateTime!.Value));
        var visits = await GetVisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), zone, ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && !IsRemoved(v));
        return visit is null ? null : Pack(snapshot, visit.Id!.Value);
    }

    private static bool IsRemoved(Visit v) => v.Action is not null && v.Action == MindbodyPublicApi.Models.Enums.Action1.Removed;

    private async Task<bool> ClassVisitExistsAsync(string clientId, StudioClaim claim, CancellationToken ct)
    {
        var booking = ReadBooking(claim.Data, claim.Result);
        var zone = await _mb.GetZoneAsync(ct);
        var day = DateOnly.FromDateTime(DateTimeOffset.Parse(booking.StartTime, CultureInfo.InvariantCulture).DateTime);
        var visits = await GetVisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), zone, ct);
        return visits.Any(v => v.Id == booking.BookingId && !IsRemoved(v));
    }

    // ===== 3. book a one-to-one session ====================================================================

    public async Task<StudioBookingResponse> BookAppointmentAsync(string user, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null) throw StudioException.BadRequest("session_type_required", "sessionTypeId is required.");
        if (request.LocationId is null) throw StudioException.BadRequest("location_required", "locationId is required.");
        if (request.StartTime is null) throw StudioException.BadRequest("start_time_required", "startTime is required (ISO-8601 with offset).");

        var clientId = await EnsureClientAsync(user, request, ct);
        var norm = Normalize(user);
        var zone = await _mb.GetZoneAsync(ct);
        var wall = SiteTime.Wall(TimeZoneInfo.ConvertTime(request.StartTime.Value, zone));
        var sessionTypeId = request.SessionTypeId.Value;
        var locationId = request.LocationId.Value;
        var key = $"appointment|{norm}|{sessionTypeId}|{locationId}|{wall:yyyyMMddHHmm}";

        var settled = await _claims.FindSettledAsync(key, ct);
        if (settled is not null && await AppointmentActiveAsync(clientId, settled, ct))
        {
            return ReadBooking(settled.Data, settled.Result);
        }

        var partnerId = "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        var snapshot = new StudioBookingResponse("appointment", 0, null, sessionTypeId, locationId, SiteTime.Iso(wall, zone), SiteTime.Iso(wall, zone));

        // Booked already (another channel, or a claim we lost): the slot is then taken by this very client, so
        // availability is not asked of it again.
        Availability? availability = null;
        if (await FindAppointmentAsync(clientId, wall, sessionTypeId, partnerId, snapshot, zone, ct) is null)
        {
            var type = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
            await EnsureLocationAsync(locationId, ct);
            availability = await FindAvailabilityAsync(sessionTypeId, locationId, wall, request.StaffId, type, zone, ct);
        }

        var outcome = await _claims.RunAsync(key, "appointment", norm,
            work: async wct =>
            {
                var already = await FindAppointmentAsync(clientId, wall, sessionTypeId, partnerId, snapshot, zone, wct);
                if (already is not null) return already;
                // the booking vanished between the check and the claim: the slot must be offered after all
                var offered = availability ?? await FindAvailabilityAsync(
                    sessionTypeId, locationId, wall, request.StaffId, await GetAppointmentSessionTypeAsync(sessionTypeId, wct), zone, wct);
                var staffId = offered.Staff!.Id;
                try
                {
                    var added = await _mb.WriteAsync("AddAppointment", (token, ro) => _mb.Client.AppointmentApi.AddAppointment(
                        new AddAppointmentOperationRequest
                        {
                            SiteId = _mb.SiteId,
                            Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = locationId,
                                SessionTypeId = sessionTypeId,
                                StaffId = staffId,
                                // In a JSON body the API takes the clock reading and ignores the offset (verified against the sandbox),
                                // so the site wall clock goes out with a zero offset.
                                StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                                ApplyPayment = false,
                                PartnerExternalId = partnerId,
                            },
                        }, ro, wct), wct);
                    var appt = added.Appointment;
                    if (appt?.Id is null)
                    {
                        throw StudioException.Upstream("studio_booking_missing", "The studio system did not return the appointment.");
                    }
                    return PackBooked(snapshot, appt, wall, zone);
                }
                catch (StudioException ex) when (ex.StatusCode == 422)
                {
                    var found = await FindAppointmentAsync(clientId, wall, sessionTypeId, partnerId, snapshot, zone, wct);
                    if (found is not null) return found;
                    throw;
                }
            },
            settle: sct => FindAppointmentAsync(clientId, wall, sessionTypeId, partnerId, snapshot, zone, sct),
            stillValid: (c, vct) => AppointmentActiveAsync(clientId, c, vct), ct);

        return ReadBooking(outcome.Data, outcome.Result);
    }

    /// <summary>
    /// The answer to AddAppointment shifts its times by the site's UTC offset (verified against the sandbox), so only
    /// its id and its length are trusted: the start is the wall clock that was booked.
    /// </summary>
    private static StudioClaims.Outcome PackBooked(StudioBookingResponse snapshot, Appointment appt, DateTime wall, TimeZoneInfo zone)
    {
        var length = appt.StartDateTime is not null && appt.EndDateTime is not null && appt.EndDateTime > appt.StartDateTime
            ? appt.EndDateTime.Value - appt.StartDateTime.Value
            : TimeSpan.Zero;
        var full = snapshot with
        {
            BookingId = appt.Id!.Value,
            StartTime = SiteTime.Iso(wall, zone),
            EndTime = SiteTime.Iso(wall + length, zone),
        };
        return new StudioClaims.Outcome(appt.Id!.Value.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(full));
    }

    /// <summary>A booking read back from the appointment list (site wall clock, like availability).</summary>
    private static StudioClaims.Outcome PackAppointment(StudioBookingResponse snapshot, Appointment appt, TimeZoneInfo zone)
    {
        var start = appt.StartDateTime is null ? null : SiteTime.Iso(SiteTime.Wall(appt.StartDateTime.Value), zone);
        var end = appt.EndDateTime is null ? null : SiteTime.Iso(SiteTime.Wall(appt.EndDateTime.Value), zone);
        var full = snapshot with { BookingId = appt.Id!.Value, StartTime = start ?? snapshot.StartTime, EndTime = end ?? snapshot.EndTime };
        return new StudioClaims.Outcome(appt.Id!.Value.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(full));
    }

    private async Task EnsureLocationAsync(int locationId, CancellationToken ct)
    {
        var (locations, truncated, _) = await PageAsync("GetLocations", (limit, offset) => _mb.ReadAsync("GetLocations", async (token, ro) =>
        {
            var r = await _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, ro, ct);
            return (r.Locations, r.PaginationResponse);
        }, ct));
        if (!locations.Any(l => l.Id == locationId))
        {
            throw truncated
                ? StudioException.Unprocessable("location_unverifiable", "The location could not be confirmed against the studio's list.")
                : StudioException.Unprocessable("unknown_location", $"The studio has no location {locationId}.");
        }
    }

    private async Task<Availability> FindAvailabilityAsync(int sessionTypeId, int locationId, DateTime wall, long? staffId, SessionType type, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var (items, truncated, _) = await PageAsync("GetBookableItems", (limit, offset) => _mb.ReadAsync("GetBookableItems", async (token, ro) =>
        {
            var r = await _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStartDate = SiteTime.MidnightInstant(day, zone),
                RequestEndDate = SiteTime.MidnightInstant(day, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, ct);
            return (r.Availabilities, r.PaginationResponse);
        }, ct));

        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);
        var match = items.FirstOrDefault(a =>
            a.StartDateTime is not null && a.EndDateTime is not null && a.Staff?.Id is not null
            && (staffId is null || a.Staff.Id == staffId)
            && SiteTime.Wall(a.StartDateTime.Value) <= wall
            && wall <= (a.BookableEndDateTime is not null ? SiteTime.Wall(a.BookableEndDateTime.Value) : SiteTime.Wall(a.EndDateTime.Value) - length));
        if (match is null)
        {
            throw truncated
                ? StudioException.Unprocessable("availability_unverifiable", "Availability could not be confirmed for that time.")
                : StudioException.Unprocessable("no_availability", "No trainer is free to start that session at that time.");
        }
        return match;
    }

    private async Task<StudioClaims.Outcome?> FindAppointmentAsync(string clientId, DateTime wall, int sessionTypeId, string partnerId, StudioBookingResponse snapshot, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var appts = await GetAppointmentsAsync(clientId, null, day.AddDays(-1), day.AddDays(1), zone, ct);
        var found = appts.FirstOrDefault(a => a.PartnerExternalId == partnerId && !IsCancelled(a))
            ?? appts.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime is not null
                && SiteTime.Wall(a.StartDateTime.Value) == wall && !IsCancelled(a));
        return found?.Id is null ? null : PackAppointment(snapshot, found, zone);
    }

    private async Task<bool> AppointmentActiveAsync(string clientId, StudioClaim claim, CancellationToken ct)
    {
        var booking = ReadBooking(claim.Data, claim.Result);
        var zone = await _mb.GetZoneAsync(ct);
        var day = DateOnly.FromDateTime(DateTimeOffset.Parse(booking.StartTime, CultureInfo.InvariantCulture).DateTime);
        var appts = await GetAppointmentsAsync(clientId, booking.BookingId, day.AddDays(-1), day.AddDays(1), zone, ct);
        return appts.Any(a => a.Id == booking.BookingId && !IsCancelled(a));
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is not null && (a.Status == AppointmentStatus.Cancelled || a.Status == AppointmentStatus.LateCancelled);

    private async Task<List<Appointment>> GetAppointmentsAsync(string clientId, long? appointmentId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync("GetStaffAppointments", (limit, offset) => _mb.ReadAsync("GetStaffAppointments", async (token, ro) =>
        {
            var r = await _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteTime.MidnightInstant(from, zone),
                RequestEndDate = SiteTime.MidnightInstant(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, ct);
            return (r.Appointments, r.PaginationResponse);
        }, ct));
        _lastVisitsTruncated = truncated;
        // the provider may or may not honour an id filter next to a window: filter here either way
        return appointmentId is null ? items : items.Where(a => a.Id == appointmentId).ToList();
    }

    // ===== 4. cancel =======================================================================================

    public async Task<StudioCancelResponse> CancelClassBookingAsync(string user, long bookingId, CancellationToken ct)
    {
        var norm = Normalize(user);
        var clientId = await FindClientIdAsync(user, ct) ?? throw NoBooking();
        var cancelKey = $"cancel-class|{bookingId}";

        var prior = await _claims.FindAsync(cancelKey, ct);
        if (prior is not null && prior.ClientKey != norm) throw NoBooking();

        var zone = await _mb.GetZoneAsync(ct);
        var today = SiteTime.Today(_mb.UtcNow, zone);
        if (prior is not { Status: StudioClaim.Settled })
        {
            var visits = await GetVisitsAsync(clientId, today.AddDays(-365), today.AddDays(365), zone, ct);
            var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null && !IsRemoved(v));
            if (visit is null && prior is null)
            {
                throw _lastVisitsTruncated
                    ? StudioException.Unprocessable("booking_unverifiable", "The booking could not be checked against the studio's records.")
                    : NoBooking();
            }

            // visit gone but our claim still open: an earlier attempt's outcome is settled by the claim's re-read
            await _claims.RunAsync(cancelKey, "cancel-class", norm,
                work: async wct =>
                {
                    if (visit is null) throw NoBooking();
                    try
                    {
                        await _mb.WriteAsync("RemoveClientFromClass", (token, ro) => _mb.Client.ClassApi.RemoveClientFromClass(
                            new RemoveClientFromClassOperationRequest
                            {
                                SiteId = _mb.SiteId,
                                Authorization = token,
                                Body = new RemoveClientFromClassRequest
                                {
                                    ClassId = visit.ClassId!.Value,
                                    ClientId = clientId,
                                    VisitId = checked((int)bookingId),
                                },
                            }, ro, wct), wct);
                    }
                    catch (StudioException)
                    {
                        // the provider says no: fine if the visit is gone (cancelled already), otherwise it is a refusal
                        if (!await VisitGoneAsync(clientId, bookingId, zone, wct)) throw;
                    }
                    return new StudioClaims.Outcome("cancelled", null);
                },
                settle: async sct => await VisitGoneAsync(clientId, bookingId, zone, sct) ? new StudioClaims.Outcome("cancelled", null) : null,
                stillValid: null, ct);
        }

        await _claims.RemoveByResultAsync("class", norm, bookingId.ToString(CultureInfo.InvariantCulture));
        return new StudioCancelResponse("class", bookingId, true);
    }

    private async Task<bool> VisitGoneAsync(string clientId, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = SiteTime.Today(_mb.UtcNow, zone);
        var visits = await GetVisitsAsync(clientId, today.AddDays(-365), today.AddDays(365), zone, ct);
        return !_lastVisitsTruncated && !visits.Any(v => v.Id == bookingId && !IsRemoved(v));
    }

    public async Task<StudioCancelResponse> CancelAppointmentBookingAsync(string user, long bookingId, CancellationToken ct)
    {
        var norm = Normalize(user);
        var clientId = await FindClientIdAsync(user, ct) ?? throw NoBooking();
        var cancelKey = $"cancel-appointment|{bookingId}";

        var prior = await _claims.FindAsync(cancelKey, ct);
        if (prior is not null && prior.ClientKey != norm) throw NoBooking();

        var zone = await _mb.GetZoneAsync(ct);
        var today = SiteTime.Today(_mb.UtcNow, zone);
        if (prior is not { Status: StudioClaim.Settled })
        {
            var appts = await GetAppointmentsAsync(clientId, bookingId, today.AddDays(-365), today.AddDays(365), zone, ct);
            var appt = appts.FirstOrDefault(a => a.Id == bookingId);
            if (appt is null && prior is null)
            {
                throw _lastVisitsTruncated
                    ? StudioException.Unprocessable("booking_unverifiable", "The booking could not be checked against the studio's records.")
                    : NoBooking();
            }

            // The studio's list leaves cancelled appointments out: "cancelled" is listed-as-cancelled or no longer listed.
            async Task<StudioClaims.Outcome?> CancelledAsync(CancellationToken sct)
            {
                var again = await GetAppointmentsAsync(clientId, bookingId, today.AddDays(-365), today.AddDays(365), zone, sct);
                var gone = !_lastVisitsTruncated && !again.Any(a => a.Id == bookingId);
                return gone || again.Any(a => a.Id == bookingId && IsCancelled(a)) ? new StudioClaims.Outcome("cancelled", null) : null;
            }

            if (appt is null || !IsCancelled(appt))
            {
                await _claims.RunAsync(cancelKey, "cancel-appointment", norm,
                    work: async wct =>
                    {
                        if (appt is null) throw NoBooking();
                        await _mb.WriteAsync("UpdateAppointment", (token, ro) => _mb.Client.AppointmentApi.UpdateAppointment(
                            new UpdateAppointmentOperationRequest
                            {
                                SiteId = _mb.SiteId,
                                Authorization = token,
                                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                            }, ro, wct), wct);
                        return new StudioClaims.Outcome("cancelled", null);
                    },
                    settle: CancelledAsync, stillValid: null, ct);
            }
        }

        await _claims.RemoveByResultAsync("appointment", norm, bookingId.ToString(CultureInfo.InvariantCulture));
        return new StudioCancelResponse("appointment", bookingId, true);
    }

    private static StudioException NoBooking() =>
        StudioException.NotFound("booking_not_found", "You have no such booking.");

    // ===== helpers =========================================================================================

    private static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        // a full ISO date-time: the calendar date as written
        if (text.Length >= 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return d;
        throw StudioException.BadRequest("invalid_" + name, $"{name} must be a date in the form yyyy-MM-dd.");
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw StudioException.BadRequest("invalid_range", "from must not be after to.");
        if (to.DayNumber - from.DayNumber >= MaxSpanDays)
            throw StudioException.BadRequest("range_too_long", $"The range may span at most {MaxSpanDays} days.");
    }

    /// <summary>Walks pages up to a cap; <c>truncated</c> says more existed than was read.</summary>
    private static async Task<(List<T> Items, bool Truncated, int Total)> PageAsync<T>(
        string what, Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, info) = await fetch(PageSize, all.Count);
            var got = items?.Count ?? 0;
            all.AddRange(items ?? []);
            total = info?.TotalResults ?? total;
            if (got == 0 || got < PageSize || (total is not null && all.Count >= total)) return (all, false, total ?? all.Count);
        }
        return (all, true, total ?? all.Count);
    }
}
