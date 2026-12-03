using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio bookings: reads, the shopper's own bookings and the staff features, all over Mindbody.</summary>
public partial class StudioService
{
    /// <summary>The whole-request budget; the mobile app gives up on its own clock and sends the request again.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    /// <summary>A claim younger than this belongs to a request that may still be running.</summary>
    private static readonly TimeSpan ClaimLease = TimeSpan.FromSeconds(60);

    private readonly MindbodyGateway _gateway;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, CatalogContext db, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _db = db;
        _logger = logger;
    }

    /// <summary>Bounds one request: every Mindbody call in it shares one deadline.</summary>
    private async Task<T> WithBudgetAsync<T>(CancellationToken requestCt, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time; try again.");
        }
    }

    /// <summary>A fresh short-lived token for settling an unknown outcome after the request's own budget ran out.</summary>
    private static CancellationTokenSource SettleSource() => new(TimeSpan.FromSeconds(10));

    private static string BookingId(string owner, string kind, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{owner}|{kind}|{key}"));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private StudioBookingDto ToDto(StudioBooking b) => new(
        b.Id, b.Kind, b.State == StudioBooking.CANCELLED ? "cancelled" : b.State == StudioBooking.BOOKED ? "booked" : "pending",
        b.ClassId, b.SessionTypeId, b.LocationId, b.StartTime, b.EndTime);

    // ---- the studio client --------------------------------------------------------------------

    private async Task<string> EnsureClientAsync(string user, StudioClientDetails? details, CancellationToken ct)
    {
        var row = await _db.StudioClients.FindAsync(new object[] { user }, ct);
        if (row is { State: StudioClient.ACTIVE, MindbodyClientId: not null }) return row.MindbodyClientId;

        // First booking: the studio asks for these details of every new client.
        var d = details ?? new StudioClientDetails();
        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("homeLocationId", d.HomeLocationId is > 0);
        Need("streetAddress", !string.IsNullOrWhiteSpace(d.StreetAddress));
        Need("city", !string.IsNullOrWhiteSpace(d.City));
        Need("state", !string.IsNullOrWhiteSpace(d.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d.PostalCode));
        Need("dateOfBirth", d.DateOfBirth.HasValue);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d.MobilePhone));
        Need("howHeard", !string.IsNullOrWhiteSpace(d.HowHeard));
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "dateOfBirth cannot be in the future.");

        // Names are not part of the eShop identity: use what was given, else derive from the user name.
        var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "(eShop)" : d.LastName.Trim();
        var email = user.Contains('@') ? user : null;

        await CheckClientDetailsAgainstStudioAsync(d, ct);

        // Claim: the primary key (user name) refuses a second concurrent first booking.
        var created = false;
        if (row is null)
        {
            row = new StudioClient
            {
                UserName = user, State = StudioClient.PENDING, HomeLocationId = d.HomeLocationId!.Value,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            _db.StudioClients.Add(row);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
                created = true;
            }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;
                row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, CancellationToken.None)
                      ?? throw new StudioException(409, "Your studio profile is being set up; try again.");
                if (row is { State: StudioClient.ACTIVE, MindbodyClientId: not null }) return row.MindbodyClientId;
                _db.StudioClients.Attach(row);
            }
        }

        if (!created)
        {
            // Pending: an earlier first booking may have created the client already.
            var known = await FindClientIdAsync(first, last, email, ct);
            if (known != null) return await ActivateClientAsync(row, known);
            if (DateTimeOffset.UtcNow - row.UpdatedAt < ClaimLease)
                throw new StudioException(409, "Your studio profile is being set up; try again in a moment.");
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.Version++;
            try { await _db.SaveChangesAsync(CancellationToken.None); }
            catch (DbUpdateConcurrencyException) { throw new StudioException(409, "Your studio profile is being set up; try again in a moment."); }
        }

        try
        {
            var response = await _gateway.CallAsync(token => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = d.StreetAddress!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(d.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = d.HowHeard!.Trim(),
                    HomeLocation = new Location { Id = d.HomeLocationId },
                },
            }, cancellationToken: ct), ct, isWrite: true);

            // "PartialSuccess" still means the client exists.
            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new StudioOutcomeUnknownException("The studio system's answer about your profile could not be read.");
            _logger.LogInformation("Studio client created for {User}", user);
            return await ActivateClientAsync(row, id);
        }
        catch (Exception ex) when (ex is StudioOutcomeUnknownException or OperationCanceledException)
        {
            using var settle = SettleSource();
            var known = await TryFindClientIdAsync(first, last, email, settle.Token);
            if (known != null) return await ActivateClientAsync(row, known);
            _logger.LogWarning("Studio client creation for {User} has an unknown outcome; left pending", user);
            throw new StudioOutcomeUnknownException("The studio system did not confirm your profile in time; try again.", ex);
        }
        catch (StudioException ex)
        {
            // The studio refused. If the client turns out to exist already (duplicate), use it; else release the claim.
            using var settle = SettleSource();
            var known = await TryFindClientIdAsync(first, last, email, settle.Token);
            if (known != null) return await ActivateClientAsync(row, known);
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogWarning("Studio client creation refused for {User}: {Reason}", user, ex.Message);
            throw;
        }
    }

    private async Task<string> ActivateClientAsync(StudioClient row, string mindbodyId)
    {
        row.State = StudioClient.ACTIVE;
        row.MindbodyClientId = mindbodyId;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
        return mindbodyId;
    }

    private async Task<string?> TryFindClientIdAsync(string first, string last, string? email, CancellationToken ct)
    {
        try { return await FindClientIdAsync(first, last, email, ct); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException) { return null; }
    }

    private async Task<string?> FindClientIdAsync(string first, string last, string? email, CancellationToken ct)
    {
        if (email is null) return null; // the duplicate lookup needs all three
        var r = await _gateway.CallAsync(token => _gateway.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestFirstName = first,
            RequestLastName = last,
            RequestEmail = email,
        }, cancellationToken: ct), ct);
        return r.ClientDuplicates?.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id))?.Id;
    }

    /// <summary>The home location, referral type and required fields must be ones this studio accepts.</summary>
    private async Task CheckClientDetailsAgainstStudioAsync(StudioClientDetails d, CancellationToken ct)
    {
        var (locations, locTruncated) = await _gateway.ReadAllAsync<Location>(async (token, offset, limit) =>
        {
            var r = await _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gateway.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
        {
            if (locTruncated) throw new StudioException(503, "The studio's locations could not be read in full; try again.");
            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");
        }

        var referrals = await _gateway.CallAsync(token => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = token }, cancellationToken: ct), ct);
        var types = referrals.ReferralTypes ?? [];
        var matched = types.FirstOrDefault(t => string.Equals(t, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (matched is null)
            throw new StudioException(400, "howHeard must be one of: " + string.Join(", ", types) + ".");
        d.HowHeard = matched;

        var required = await _gateway.CallAsync(token => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gateway.SiteId, Authorization = token }, cancellationToken: ct), ct);
        // Every field this feature collects is mandatory already; anything else the studio requires cannot be supplied here.
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation",
        };
        var unsupplied = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unsupplied.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unsupplied) + ", which this app cannot collect.");
    }

    private async Task<string> RequireActiveClientAsync(string user, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user, ct);
        if (row is { State: StudioClient.ACTIVE, MindbodyClientId: not null }) return row.MindbodyClientId;
        throw new StudioException(409, $"{user} has no studio client record yet.");
    }
}
