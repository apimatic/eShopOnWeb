using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio clients, bookings and cancellations. Every write takes a claim in the database first.</summary>
public class StudioBookings
{
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PendingStale = TimeSpan.FromSeconds(30);
    private const string KindClass = "class";
    private const string KindAppointment = "appointment";

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioReads _reads;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioBookings> _logger;

    public StudioBookings(
        MindbodyGateway gateway,
        SiteClock clock,
        StudioReads reads,
        CatalogContext db,
        UserManager<ApplicationUser> users,
        TimeProvider time,
        ILogger<StudioBookings> logger)
    {
        _gateway = gateway;
        _clock = clock;
        _reads = reads;
        _db = db;
        _users = users;
        _time = time;
        _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The store refused a claim because its key is taken (SQL Server raises DbUpdateException, the in-memory store ArgumentException).</summary>
    private static bool IsClaimConflict(Exception ex) => ex is DbUpdateException and not DbUpdateConcurrencyException || ex is ArgumentException;

    // =====================================================================================================
    // Studio client: created once per eShop user, at the home location chosen on the first booking
    // =====================================================================================================

    private sealed record NewClient(
        string FirstName, string LastName, string Street, string City, string State, string PostalCode,
        DateOnly BirthDate, string MobilePhone, string ReferredBy, int HomeLocationId, string? Email);

    public async Task<StudioClient> EnsureClientAsync(string userName, StudioClientDetails? details, bool createIfMissing, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row is { State: "Ready" })
        {
            return row;
        }

        if (row is null)
        {
            if (!createIfMissing)
            {
                throw StudioException.Conflict("That shopper is not a studio client yet; they create their client record with their first booking.");
            }

            var prepared = await PrepareNewClientAsync(userName, details, ct);
            var claim = new StudioClient
            {
                UserName = userName,
                NewId = "es" + Guid.NewGuid().ToString("N")[..20],
                HomeLocationId = prepared.HomeLocationId,
                State = "Pending",
                CreatedUtc = Now,
                UpdatedUtc = Now,
            };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct); // primary key = user name: the second caller is refused here
            }
            catch (Exception ex) when (IsClaimConflict(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                return await ResumeClientAsync(userName, details, ct);
            }

            return await CreateAtStudioAsync(claim, prepared, ct);
        }

        return await ResumeClientAsync(userName, details, ct);
    }

    /// <summary>Another request (or an earlier attempt) holds the claim: wait for it, or settle it if it was abandoned.</summary>
    private async Task<StudioClient> ResumeClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + PendingWait;
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is null)
            {
                // The other request was refused and released its claim: start over once.
                return await EnsureClientAsync(userName, details, true, ct);
            }

            if (row.State == "Ready")
            {
                return row;
            }

            var age = Now - row.UpdatedUtc;
            if (age >= PendingStale)
            {
                break;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                throw StudioException.Conflict("Your studio client record is being created. Please try again in a moment.");
            }

            await Task.Delay(400, ct);
        }

        // Abandoned claim (the studio may or may not have created the client): take it over, then look it up by NewId.
        var stale = await _db.StudioClients.FirstAsync(c => c.UserName == userName, ct);
        if (stale.State == "Ready")
        {
            return stale;
        }

        stale.UpdatedUtc = Now;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw StudioException.Conflict("Your studio client record is being created. Please try again in a moment.");
        }

        var existing = await FindClientByNewIdAsync(stale.NewId, ct);
        if (existing is not null)
        {
            stale.ClientId = existing;
            stale.State = "Ready";
            stale.UpdatedUtc = Now;
            await _db.SaveChangesAsync(ct);
            return stale;
        }

        var prepared = await PrepareNewClientAsync(userName, details, ct);
        return await CreateAtStudioAsync(stale, prepared, ct);
    }

    private async Task<string?> FindClientByNewIdAsync(string newId, CancellationToken ct)
    {
        var response = await _gateway.Call((auth, c) => _gateway.Client.ClientApi.GetClients(new()
        {
            SiteId = _gateway.SiteId,
            Authorization = auth,
            RequestClientIDs = new[] { newId },
            RequestIncludeInactive = true,
        }, cancellationToken: c), ct);
        return response.Clients?.FirstOrDefault()?.Id;
    }

    private async Task<StudioClient> CreateAtStudioAsync(StudioClient claim, NewClient p, CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(p.Email))
            {
                var duplicates = await _gateway.Call((auth, c) => _gateway.Client.ClientApi.GetClientDuplicates(new()
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    RequestFirstName = p.FirstName,
                    RequestLastName = p.LastName,
                    RequestEmail = p.Email,
                }, cancellationToken: c), ct);
                if (duplicates.ClientDuplicates is { Count: > 0 })
                {
                    throw StudioException.Conflict("The studio already has a client with that name and email. Please ask the front desk to link your account.");
                }
            }

            var clientId = await _gateway.Write<string>(
                async (auth, c) =>
                {
                    var created = await _gateway.Client.ClientApi.AddClient(new()
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = auth,
                        Body = new AddClientRequest
                        {
                            FirstName = p.FirstName,
                            LastName = p.LastName,
                            AddressLine1 = p.Street,
                            City = p.City,
                            State = p.State,
                            PostalCode = p.PostalCode,
                            BirthDate = new DateTimeOffset(p.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                            MobilePhone = p.MobilePhone,
                            Email = p.Email,
                            ReferredBy = p.ReferredBy,
                            HomeLocation = new Location { Id = p.HomeLocationId },
                            NewId = claim.NewId,
                        },
                    }, cancellationToken: c);
                    return created.Client?.Id
                        ?? throw new StudioException(502, "The studio did not return the new client.");
                },
                settle: c => FindClientByNewIdAsync(claim.NewId, c),
                ct);

            claim.ClientId = clientId;
            claim.State = "Ready";
            claim.UpdatedUtc = Now;
            claim.HomeLocationId = p.HomeLocationId;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Studio client created for {User}.", claim.UserName);
            return claim;
        }
        catch (StudioException ex) when (!ex.OutcomeUnknown)
        {
            // Refused: release the claim so the shopper can fix the details and try again.
            _db.StudioClients.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<NewClient> PrepareNewClientAsync(string userName, StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(name);
            }
        }

        if (d?.HomeLocationId is null) missing.Add("client.homeLocationId");
        Need(d?.FirstName, "client.firstName");
        Need(d?.LastName, "client.lastName");
        Need(d?.Street, "client.street");
        Need(d?.City, "client.city");
        Need(d?.State, "client.state");
        Need(d?.PostalCode, "client.postalCode");
        Need(d?.DateOfBirth, "client.dateOfBirth");
        Need(d?.MobilePhone, "client.mobilePhone");
        Need(d?.ReferredBy, "client.referredBy");
        if (missing.Count > 0 || d is null)
        {
            throw StudioException.BadRequest("Your first booking needs these studio client details: " + string.Join(", ", missing) + ".");
        }

        if (!DateOnly.TryParseExact(d.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) || birth.Year < 1900)
        {
            throw StudioException.BadRequest("client.dateOfBirth must be a past date such as 1990-05-17.");
        }

        var phone = d.MobilePhone!.Trim();
        if (phone.Count(char.IsDigit) < 7 || phone.Any(ch => !(char.IsDigit(ch) || ch is '+' or ' ' or '-' or '(' or ')' or '.')))
        {
            throw StudioException.BadRequest("client.mobilePhone is not a valid phone number.");
        }

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;

        // Values the studio itself defines: the home location and the way they heard of the studio.
        var (locations, _) = await Paging.ReadAll<Location>(async (offset, limit) =>
        {
            var page = await _gateway.Call((auth, c) => _gateway.Client.SiteApi.GetLocations(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (page.Locations, page.PaginationResponse?.TotalResults);
        });
        if (locations.All(l => l.Id != d.HomeLocationId))
        {
            throw StudioException.BadRequest("client.homeLocationId is not one of the studio's locations.");
        }

        var referrals = await _gateway.Call((auth, c) => _gateway.Client.ClientApi.GetClientReferralTypes(new()
        {
            SiteId = _gateway.SiteId,
            Authorization = auth,
        }, cancellationToken: c), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
        {
            throw StudioException.BadRequest("client.referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        }

        // Anything else the studio insists on that we cannot collect cannot be satisfied by the shopper either.
        var required = await _gateway.Call((auth, c) => _gateway.Client.ClientApi.GetRequiredClientFields(new()
        {
            SiteId = _gateway.SiteId,
            Authorization = auth,
        }, cancellationToken: c), ct);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "Email", "HomeLocation",
        };
        var unknown = (required.RequiredClientFields ?? []).Where(f => !known.Contains(f)).ToList();
        if (unknown.Count > 0)
        {
            throw new StudioException(422, "The studio requires details this app cannot collect: " + string.Join(", ", unknown) + ".");
        }

        if (string.IsNullOrWhiteSpace(email) && (required.RequiredClientFields ?? []).Contains("Email", StringComparer.OrdinalIgnoreCase))
        {
            throw StudioException.BadRequest("Your account has no email address, which the studio requires.");
        }

        return new NewClient(
            d.FirstName!.Trim(), d.LastName!.Trim(), d.Street!.Trim(), d.City!.Trim(), d.State!.Trim(), d.PostalCode!.Trim(),
            birth, phone, referral, d.HomeLocationId!.Value, email);
    }

    // =====================================================================================================
    // Book a class
    // =====================================================================================================

    public async Task<StudioBookingResponse> BookClassAsync(
        string userName, int classId, StudioClientDetails? details, bool byFrontDesk, CancellationToken ct)
    {
        var targetKey = $"class:{classId}";
        var client = await EnsureClientAsync(userName, details, createIfMissing: !byFrontDesk || details is not null, ct);
        var clientId = client.ClientId!;
        var earlier = await FindBookedAsync(userName, targetKey, ct);
        if (earlier is not null)
        {
            return earlier;
        }

        var zone = await _clock.GetZoneAsync(ct);
        var now = _clock.UtcNow;

        // The class must be one the studio's timetable returns (never an id taken on trust).
        var today = await _clock.TodayAsync(ct);
        var found = await _gateway.Call((auth, c) => _gateway.Client.ClassApi.GetClasses(new()
        {
            SiteId = _gateway.SiteId,
            Authorization = auth,
            RequestClassIds = new[] { classId },
            RequestStartDateTime = SiteClock.FromWall(zone, today.AddDays(-1).ToDateTime(TimeOnly.MinValue)),
            RequestEndDateTime = SiteClock.FromWall(zone, today.AddDays(366).ToDateTime(TimeOnly.MinValue)),
            RequestHideCanceledClasses = false,
            RequestSchedulingWindow = !byFrontDesk,
            RequestClientId = clientId,
            RequestLimit = 10,
        }, cancellationToken: c), ct);

        var cls = found.Classes?.FirstOrDefault(c => c.Id == classId)
            ?? throw StudioException.NotFound("There is no such class in the timetable" + (byFrontDesk ? "." : " that you can book."));
        var refusal = byFrontDesk ? ClassRules.CommonRefusal(cls, zone, now) : ClassRules.RefusalForShopper(cls, zone, now);
        if (refusal is not null && !await ClaimExistsAsync(userName, targetKey, ct))
        {
            throw StudioException.Conflict(refusal);
        }

        var start = SiteClock.FromWire(zone, cls.StartDateTime!.Value);
        var end = SiteClock.FromWire(zone, cls.EndDateTime!.Value);

        return await RunBookingAsync(
            userName, KindClass, targetKey, classId, clientId,
            book: async c =>
            {
                var booked = await _gateway.Write<StudioBookingResponse>(
                    async (auth, t) =>
                    {
                        var response = await _gateway.Client.ClassApi.AddClientToClass(new()
                        {
                            SiteId = _gateway.SiteId,
                            Authorization = auth,
                            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                        }, cancellationToken: t);
                        var visit = response.Visit;
                        if (visit?.Id is null)
                        {
                            throw new StudioException(502, "The studio did not confirm the booking.");
                        }

                        if (visit.WaitlistEntryId is not null)
                        {
                            throw StudioException.Conflict("That class is full; you were not booked.");
                        }

                        return ClassResponse(visit.Id.Value, classId, cls, start, end);
                    },
                    settle: async t =>
                    {
                        var visit = await FindVisitAsync(clientId, start, v => v.ClassId == classId, t);
                        return visit?.Id is null ? null : ClassResponse(visit.Id.Value, classId, cls, start, end);
                    },
                    c);
                return booked;
            },
            settleExisting: async c =>
            {
                var visit = await FindVisitAsync(clientId, start, v => v.ClassId == classId, c);
                return visit?.Id is null ? null : ClassResponse(visit.Id.Value, classId, cls, start, end);
            },
            ct);
    }

    /// <summary>A retry of a booking that already succeeded gets the same answer, whatever the class looks like now.</summary>
    private async Task<StudioBookingResponse?> FindBookedAsync(string userName, string targetKey, CancellationToken ct)
    {
        var row = await _db.StudioBookingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserName == userName && c.TargetKey == targetKey, ct);
        return row is { State: "Booked", ResponseJson: not null }
            ? JsonSerializer.Deserialize<StudioBookingResponse>(row.ResponseJson)
            : null;
    }

    private async Task<bool> ClaimExistsAsync(string userName, string targetKey, CancellationToken ct) =>
        await _db.StudioBookingClaims.AsNoTracking().AnyAsync(c => c.UserName == userName && c.TargetKey == targetKey, ct);

    private static StudioBookingResponse ClassResponse(long bookingId, int classId, Class cls, DateTimeOffset start, DateTimeOffset end) => new()
    {
        Kind = KindClass,
        BookingId = bookingId,
        ClassId = classId,
        LocationId = cls.Location?.Id,
        StaffId = cls.Staff?.Id,
        StartTime = start,
        EndTime = end,
    };

    /// <summary>The client's own schedule entry (not cancelled) around a day; used to settle unknown outcomes and ownership.</summary>
    private async Task<VisitWithWaitlistInfo?> FindVisitAsync(string clientId, DateTimeOffset around, Func<VisitWithWaitlistInfo, bool> match, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = around.DateTime.Date;
        var (visits, _) = await Paging.ReadAll<VisitWithWaitlistInfo>(async (offset, limit) =>
        {
            var page = await _gateway.Call((auth, c) => _gateway.Client.ClientApi.GetClientSchedule(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.FromWall(zone, day.AddDays(-1)),
                RequestEndDate = SiteClock.FromWall(zone, day.AddDays(2)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (page.Visits, page.PaginationResponse?.TotalResults);
        });

        return visits.FirstOrDefault(v => match(v) && v.LateCancelled != true && !IsCancelled(v.AppointmentStatus?.Value));
    }

    private static bool IsCancelled(string? status) =>
        string.Equals(status, "Cancelled", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "LateCancelled", StringComparison.OrdinalIgnoreCase);

    // =====================================================================================================
    // Book a one-to-one session
    // =====================================================================================================

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        var client = await EnsureClientAsync(userName, request.Client, createIfMissing: true, ct);
        var clientId = client.ClientId!;
        var earlierKey = $"appt:{request.SessionTypeId}:{request.StartTime.UtcDateTime:yyyyMMddHHmm}";
        var earlier = await FindBookedAsync(userName, earlierKey, ct);
        if (earlier is not null)
        {
            return earlier;
        }

        var sessionType = await _reads.FindAppointmentSessionTypeAsync(request.SessionTypeId, onlineOnly: false, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var start = SiteClock.FromInstant(zone, request.StartTime);
        if (start <= _clock.UtcNow)
        {
            throw StudioException.BadRequest("startTime must be in the future.");
        }

        var locationId = request.LocationId ?? client.HomeLocationId;
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? 60);
        var end = SiteClock.FromInstant(zone, start + length);
        var dayStart = SiteClock.FromWall(zone, start.DateTime.Date);

        // The studio says who can take a session at that time: the start must lie inside a returned availability.
        var (availabilities, truncated) = await Paging.ReadAll<Availability>(async (offset, limit) =>
        {
            var page = await _gateway.Call((auth, c) => _gateway.Client.AppointmentApi.GetBookableItems(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestSessionTypeIds = new[] { request.SessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStaffIds = request.StaffId is null ? null : new[] { request.StaffId.Value },
                RequestStartDate = dayStart,
                RequestEndDate = dayStart,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (page.Availabilities, page.PaginationResponse?.TotalResults);
        });

        var wall = start.DateTime;
        var match = availabilities
            .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null)
            .Where(a => a.Location?.Id is null || a.Location.Id == locationId)
            .Where(a => request.StaffId is null || a.Staff!.Id == request.StaffId)
            .Where(a =>
            {
                var from = a.StartDateTime!.Value.DateTime;
                var lastStart = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime ?? from;
                return wall >= from && wall <= lastStart;
            })
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (match is null)
        {
            if (truncated)
            {
                throw new StudioException(503, "The availability could not be read completely. Please try again.");
            }

            throw StudioException.Conflict("No trainer is free for that session at that time.");
        }

        var staffId = match.Staff!.Id!.Value;
        var key = $"appt:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";

        StudioBookingResponse Response(long id) => new()
        {
            Kind = KindAppointment,
            BookingId = id,
            SessionTypeId = request.SessionTypeId,
            StaffId = staffId,
            LocationId = locationId,
            StartTime = start,
            EndTime = end,
        };

        async Task<StudioBookingResponse?> Find(CancellationToken c)
        {
            var (list, _) = await Paging.ReadAll<Appointment>(async (offset, limit) =>
            {
                var page = await _gateway.Call((auth, t) => _gateway.Client.AppointmentApi.GetStaffAppointments(new()
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestStartDate = dayStart,
                    RequestEndDate = dayStart,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: t), c);
                return (page.Appointments, page.PaginationResponse?.TotalResults);
            });
            var existing = list.FirstOrDefault(a =>
                a.Id is not null && a.SessionTypeId == request.SessionTypeId && a.StaffId == staffId
                && a.StartDateTime?.DateTime == wall && a.Status is not null && !IsCancelled(a.Status.Value));
            return existing?.Id is null ? null : Response(existing.Id.Value);
        }

        return await RunBookingAsync(
            userName, KindAppointment, key, request.SessionTypeId, clientId,
            book: c => _gateway.Write<StudioBookingResponse>(
                async (auth, t) =>
                {
                    var response = await _gateway.Client.AppointmentApi.AddAppointment(new()
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = auth,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = locationId,
                            SessionTypeId = request.SessionTypeId,
                            StaffId = staffId,
                            StartDateTime = start,
                            EndDateTime = end,
                        },
                    }, cancellationToken: t);
                    var id = response.Appointment?.Id ?? throw new StudioException(502, "The studio did not confirm the booking.");
                    return Response(id);
                },
                settle: Find,
                c),
            settleExisting: Find,
            ct);
    }

    // =====================================================================================================
    // Duplicate-safe booking: claim -> studio call -> record the result
    // =====================================================================================================

    private async Task<StudioBookingResponse> RunBookingAsync(
        string userName, string kind, string targetKey, int targetId, string clientId,
        Func<CancellationToken, Task<StudioBookingResponse>> book,
        Func<CancellationToken, Task<StudioBookingResponse?>> settleExisting,
        CancellationToken ct)
    {
        var claim = new StudioBookingClaim
        {
            UserName = userName,
            TargetKey = targetKey,
            Kind = kind,
            TargetId = targetId,
            ClientId = clientId,
            State = "Pending",
            CreatedUtc = Now,
            UpdatedUtc = Now,
        };
        _db.StudioBookingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct); // composite primary key: a second request for the same booking is refused here
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return await ResumeBookingAsync(userName, kind, targetKey, targetId, clientId, book, settleExisting, ct);
        }

        return await ExecuteClaimedBookingAsync(claim, book, ct);
    }

    private async Task<StudioBookingResponse> ExecuteClaimedBookingAsync(
        StudioBookingClaim claim, Func<CancellationToken, Task<StudioBookingResponse>> book, CancellationToken ct)
    {
        try
        {
            var result = await book(ct);
            claim.State = "Booked";
            claim.MindbodyBookingId = result.BookingId;
            claim.ResponseJson = JsonSerializer.Serialize(result);
            claim.UpdatedUtc = Now;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Studio {Kind} booking made for {User}.", claim.Kind, claim.UserName);
            return result;
        }
        catch (StudioException ex) when (!ex.OutcomeUnknown)
        {
            _db.StudioBookingClaims.Remove(claim); // refused: release the claim
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        // An unknown outcome leaves the claim Pending: the next retry settles it before doing anything else.
    }

    private async Task<StudioBookingResponse> ResumeBookingAsync(
        string userName, string kind, string targetKey, int targetId, string clientId,
        Func<CancellationToken, Task<StudioBookingResponse>> book,
        Func<CancellationToken, Task<StudioBookingResponse?>> settleExisting,
        CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + PendingWait;
        while (true)
        {
            var row = await _db.StudioBookingClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserName == userName && c.TargetKey == targetKey, ct);
            if (row is null)
            {
                // The earlier request was refused and released its claim: this one starts over (once more through the claim).
                return await RunBookingAsync(userName, kind, targetKey, targetId, clientId, book, settleExisting, ct);
            }

            if (row.State == "Booked" && row.ResponseJson is not null)
            {
                return JsonSerializer.Deserialize<StudioBookingResponse>(row.ResponseJson)!; // the same answer as the first time
            }

            if (Now - row.UpdatedUtc >= PendingStale)
            {
                break;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                throw StudioException.Conflict("That booking is being processed. Please try again in a moment.");
            }

            await Task.Delay(400, ct);
        }

        // Abandoned claim: the studio may have booked it. Take it over and look before booking again.
        var stale = await _db.StudioBookingClaims.FirstAsync(c => c.UserName == userName && c.TargetKey == targetKey, ct);
        if (stale.State == "Booked" && stale.ResponseJson is not null)
        {
            return JsonSerializer.Deserialize<StudioBookingResponse>(stale.ResponseJson)!;
        }

        stale.UpdatedUtc = Now;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw StudioException.Conflict("That booking is being processed. Please try again in a moment.");
        }

        var existing = await settleExisting(ct);
        if (existing is not null)
        {
            stale.State = "Booked";
            stale.MindbodyBookingId = existing.BookingId;
            stale.ResponseJson = JsonSerializer.Serialize(existing);
            stale.UpdatedUtc = Now;
            await _db.SaveChangesAsync(ct);
            return existing;
        }

        return await ExecuteClaimedBookingAsync(stale, book, ct);
    }

    // =====================================================================================================
    // Cancel
    // =====================================================================================================

    public Task CancelClassAsync(string userName, long bookingId, CancellationToken ct) => CancelAsync(userName, KindClass, bookingId, ct);

    public Task CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct) => CancelAsync(userName, KindAppointment, bookingId, ct);

    private async Task CancelAsync(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var key = $"{kind}:{bookingId}";
        var tomb = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (tomb is not null)
        {
            if (tomb.UserName != userName)
            {
                throw StudioException.NotFound("There is no such booking of yours.");
            }

            if (await WaitForCancelAsync(key, tomb, ct))
            {
                return; // already cancelled: a repeated request gets the same success
            }
        }

        // Ownership: a booking this app made for the caller, or else one the studio shows on the caller's own schedule.
        var booking = await _db.StudioBookingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Kind == kind && c.MindbodyBookingId == bookingId, ct);
        if (booking is not null && booking.UserName != userName)
        {
            throw StudioException.NotFound("There is no such booking of yours.");
        }

        string? clientId = booking?.ClientId;
        int? classId = booking is not null && kind == KindClass ? booking.TargetId : null;
        DateTimeOffset around = _clock.UtcNow;
        if (booking is not null && booking.ResponseJson is not null)
        {
            around = JsonSerializer.Deserialize<StudioBookingResponse>(booking.ResponseJson)!.StartTime;
        }

        if (booking is null)
        {
            var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName && c.State == "Ready", ct)
                ?? throw StudioException.NotFound("There is no such booking of yours.");
            clientId = client.ClientId;
            var visit = await FindOwnedVisitAsync(clientId!, kind, bookingId, ct)
                ?? throw StudioException.NotFound("There is no such booking of yours.");
            classId = visit.ClassId;
            around = visit.StartDateTime ?? around;
        }

        var claim = new StudioCancelClaim { Key = key, UserName = userName, State = "Pending", CreatedUtc = Now, UpdatedUtc = Now };
        if (tomb is null)
        {
            _db.StudioCancelClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct); // primary key = booking: a second cancel of the same booking is refused here
            }
            catch (Exception ex) when (IsClaimConflict(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                var other = await _db.StudioCancelClaims.AsNoTracking().FirstAsync(c => c.Key == key, ct);
                if (other.UserName != userName)
                {
                    throw StudioException.NotFound("There is no such booking of yours.");
                }

                if (await WaitForCancelAsync(key, other, ct))
                {
                    return;
                }

                claim = await TakeOverCancelAsync(key, ct);
            }
        }
        else
        {
            claim = await TakeOverCancelAsync(key, ct);
        }

        try
        {
            if (kind == KindClass)
            {
                var id = classId ?? throw new StudioException(502, "The class of that booking is not known.");
                await _gateway.Write<string>(
                    async (auth, t) =>
                    {
                        await _gateway.Client.ClassApi.RemoveClientFromClass(new()
                        {
                            SiteId = _gateway.SiteId,
                            Authorization = auth,
                            Body = new RemoveClientFromClassRequest
                            {
                                ClassId = id,
                                ClientId = clientId,
                                VisitId = bookingId is > 0 and <= int.MaxValue ? (int)bookingId : null,
                            },
                        }, cancellationToken: t);
                        return "done";
                    },
                    settle: async t => await FindVisitAsync(clientId!, around, v => v.Id == bookingId, t) is null ? "done" : null,
                    ct);
            }
            else
            {
                await _gateway.Write<string>(
                    async (auth, t) =>
                    {
                        var response = await _gateway.Client.AppointmentApi.UpdateAppointment(new()
                        {
                            SiteId = _gateway.SiteId,
                            Authorization = auth,
                            Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                        }, cancellationToken: t);
                        return response.Appointment?.Status?.Value ?? "done";
                    },
                    settle: async t =>
                    {
                        var page = await _gateway.Call((auth, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new()
                        {
                            SiteId = _gateway.SiteId,
                            Authorization = auth,
                            RequestAppointmentIds = new[] { (int)bookingId },
                            RequestClientId = clientId,
                            RequestStartDate = _clock.UtcNow.AddDays(-1),
                            RequestEndDate = _clock.UtcNow.AddDays(366),
                        }, cancellationToken: c), t);
                        var appt = page.Appointments?.FirstOrDefault(a => a.Id == bookingId);
                        return appt is null || IsCancelled(appt.Status?.Value) ? "done" : null;
                    },
                    ct);
            }
        }
        catch (StudioException ex) when (!ex.OutcomeUnknown)
        {
            _db.StudioCancelClaims.Remove(claim); // refused: release the claim
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        claim.State = "Done";
        claim.UpdatedUtc = Now;
        var owned = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.MindbodyBookingId == bookingId && c.UserName == userName, CancellationToken.None);
        if (owned is not null)
        {
            _db.StudioBookingClaims.Remove(owned); // the shopper can book that class again later
        }

        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Studio {Kind} booking cancelled for {User}.", kind, userName);
    }

    /// <summary>True once the cancellation is done; false when its claim was abandoned and must be redone.</summary>
    private async Task<bool> WaitForCancelAsync(string key, StudioCancelClaim row, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + PendingWait;
        while (true)
        {
            if (row.State == "Done")
            {
                return true;
            }

            if (Now - row.UpdatedUtc >= PendingStale)
            {
                return false;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                throw StudioException.Conflict("That booking is being cancelled. Please try again in a moment.");
            }

            await Task.Delay(400, ct);
            var fresh = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (fresh is null)
            {
                return false;
            }

            row = fresh;
        }
    }

    private async Task<StudioCancelClaim> TakeOverCancelAsync(string key, CancellationToken ct)
    {
        var row = await _db.StudioCancelClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row is null)
        {
            throw StudioException.Conflict("That booking is being cancelled. Please try again in a moment.");
        }

        row.State = "Pending";
        row.UpdatedUtc = Now;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw StudioException.Conflict("That booking is being cancelled. Please try again in a moment.");
        }

        return row;
    }

    private async Task<VisitWithWaitlistInfo?> FindOwnedVisitAsync(string clientId, string kind, long bookingId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var (visits, _) = await Paging.ReadAll<VisitWithWaitlistInfo>(async (offset, limit) =>
        {
            var page = await _gateway.Call((auth, c) => _gateway.Client.ClientApi.GetClientSchedule(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.FromWall(zone, today.ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = SiteClock.FromWall(zone, today.AddDays(366).ToDateTime(TimeOnly.MinValue)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (page.Visits, page.PaginationResponse?.TotalResults);
        });

        return kind == KindClass
            ? visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null)
            : visits.FirstOrDefault(v => v.AppointmentId == bookingId);
    }
}
