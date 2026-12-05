using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// A shopper is a studio client, created once from their eShop identity. The <see cref="StudioClient"/> row is the claim:
/// it is inserted before Mindbody is called, so concurrent first bookings (or a client that re-sends) create one client.
/// </summary>
public class StudioClientService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly StudioGateway _gateway;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(AppIdentityDbContext db, UserManager<ApplicationUser> users, StudioGateway gateway, ILogger<StudioClientService> logger)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<StudioClient?> FindCreatedAsync(string userName, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        return row is { Status: StudioClient.Created } ? row : null;
    }

    /// <summary>Returns the shopper's studio client, creating it (once) from <paramref name="details"/> when they have none.</summary>
    public async Task<StudioClient> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        for (var round = 0; round < 4; round++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is { Status: StudioClient.Created }) return row;

            if (row is null)
            {
                var user = await _users.FindByNameAsync(userName) ?? throw new StudioException(HttpStatusCode.Unauthorized, "The signed-in shopper no longer exists.");
                var prepared = await PrepareAsync(user, details, ct);   // validates before anything is claimed
                var claim = new StudioClient { UserName = userName, Status = StudioClient.Creating };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
                {
                    // Somebody else holds the claim: wait for their result instead of creating a second client.
                    _db.ChangeTracker.Clear();
                    continue;
                }
                return await CreateAsync(claim, prepared, ct);
            }

            // A claim exists and is still being worked on: wait for it to settle (created, or released after a refusal).
            if (DateTime.UtcNow - row.CreatedUtc > StaleClaim && await TryTakeOverAsync(row.UserName, ct))
            {
                var user = await _users.FindByNameAsync(userName) ?? throw new StudioException(HttpStatusCode.Unauthorized, "The signed-in shopper no longer exists.");
                var prepared = await PrepareAsync(user, details, ct);
                var taken = await _db.StudioClients.FirstAsync(c => c.UserName == userName, ct);
                return await CreateAsync(taken, prepared, ct);
            }
            var settled = await WaitSettledAsync(userName, ct);
            if (settled is { Status: StudioClient.Created }) return settled;
            if (settled is not null) throw StudioException.Conflict("Your studio registration is still in progress; try again shortly.");
        }
        throw StudioException.Conflict("Your studio registration is still in progress; try again shortly.");
    }

    private async Task<StudioClient?> WaitSettledAsync(string userName, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is null || row.Status == StudioClient.Created || DateTime.UtcNow >= until) return row;
            await Task.Delay(PollInterval, ct);
        }
    }

    private async Task<bool> TryTakeOverAsync(string userName, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row is null || row.Status != StudioClient.Creating) return false;
        row.CreatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); return false; }
    }

    private sealed record Prepared(string FirstName, string LastName, string Email, int LocationId, string Address, string City, string State,
        string PostalCode, DateTime BirthDate, string Mobile, string ReferredBy);

    /// <summary>Everything that can be checked without a write: required details, home location, referral type.</summary>
    private async Task<Prepared> PrepareAsync(ApplicationUser user, StudioClientDetails? d, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.Unprocessable("This is your first studio booking; please also provide: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(d.DateOfBirth!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth > DateOnly.FromDateTime(DateTime.UtcNow))
            throw StudioException.Unprocessable("'dateOfBirth' must be a past date such as 1990-04-23.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.Unprocessable("Your account has no e-mail address, which the studio needs.");

        var locations = await _gateway.LocationsAsync(ct);
        if (!locations.Items.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.Unprocessable($"Home location {d.HomeLocationId} is not one of the studio locations.");

        var referrals = await _gateway.ReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.Unprocessable("'referredBy' must be one of: " + string.Join(", ", referrals) + ".");

        var local = user.Email!.Split('@')[0];
        return new Prepared(
            string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName!.Trim(),
            string.IsNullOrWhiteSpace(d.LastName) ? "eShop" : d.LastName!.Trim(),
            user.Email!, d.HomeLocationId!.Value, d.AddressLine1!.Trim(), d.City!.Trim(), d.State!.Trim(), d.PostalCode!.Trim(),
            birth.ToDateTime(TimeOnly.MinValue), d.MobilePhone!.Trim(), referral);
    }

    private async Task<StudioClient> CreateAsync(StudioClient claim, Prepared p, CancellationToken ct)
    {
        try
        {
            (string Id, long? UniqueId) client;
            var existing = await FindByIdentityAsync(p, ct);
            if (existing is not null) client = existing.Value;   // the studio already knows this person: adopt, never create twice
            else
            {
                try
                {
                    client = await AddAsync(p, ct);
                }
                catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status == HttpStatusCode.Conflict)
                {
                    // Either the studio refused because the client exists (the create lost a race) or the answer never came:
                    // in both cases look the client up again before deciding anything.
                    var found = await FindByIdentityAsync(p, CancellationToken.None);
                    if (found is null) throw;
                    client = found.Value;
                }
            }

            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstAsync(c => c.UserName == claim.UserName, CancellationToken.None);
            row.Status = StudioClient.Created;
            row.ClientId = client.Id;
            row.UniqueId = client.UniqueId;
            row.Version = Guid.NewGuid();
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Studio client created for {UserName}", claim.UserName);
            return row;
        }
        catch
        {
            await ReleaseAsync(claim.UserName);
            throw;
        }
    }

    private async Task<(string Id, long? UniqueId)?> FindByIdentityAsync(Prepared p, CancellationToken ct)
    {
        var matches = await _gateway.ClientDuplicatesAsync(p.FirstName, p.LastName, p.Email, ct);
        var hit = matches.FirstOrDefault(m => !string.IsNullOrEmpty(m.Id)
            && string.Equals(m.Email, p.Email, StringComparison.OrdinalIgnoreCase));
        return hit is null ? null : (hit.Id!, hit.UniqueId);
    }

    private async Task<(string Id, long? UniqueId)> AddAsync(Prepared p, CancellationToken ct)
    {
        var response = await _gateway.AddClientAsync(new AddClientRequest
        {
            FirstName = p.FirstName,
            LastName = p.LastName,
            Email = p.Email,
            AddressLine1 = p.Address,
            City = p.City,
            State = p.State,
            PostalCode = p.PostalCode,
            BirthDate = new DateTimeOffset(DateTime.SpecifyKind(p.BirthDate, DateTimeKind.Unspecified), TimeSpan.Zero),
            MobilePhone = p.Mobile,
            ReferredBy = p.ReferredBy,
            HomeLocation = new MindbodyPublicApi.Models.Location { Id = p.LocationId },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        }, ct);
        // "PartialSuccess" still carries the client that was created; never call AddClient again for it.
        if (string.IsNullOrEmpty(response.Client?.Id))
            throw StudioException.BadRequest("The studio did not accept the registration details.");
        return (response.Client!.Id!, response.Client.UniqueId);
    }

    private async Task ReleaseAsync(string userName)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName && c.Status == StudioClient.Creating);
            if (row is null) return;
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the studio client claim for {UserName}", userName);
        }
    }
}
