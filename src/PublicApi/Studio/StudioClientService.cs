using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client, given with the shopper's first booking.</summary>
public class StudioProfile
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

/// <summary>Finds or creates the shopper's studio client, once, however many times the request arrives.</summary>
public class StudioClientService
{
    private static readonly TimeSpan StalePending = TimeSpan.FromMinutes(2);

    private readonly CatalogContext _db;
    private readonly StudioMindbody _mb;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, StudioMindbody mb, UserManager<ApplicationUser> users,
        ILogger<StudioClientService> logger)
    {
        _db = db;
        _mb = mb;
        _users = users;
        _logger = logger;
    }

    public async Task<string> EmailOfAsync(string buyerId)
    {
        var user = await _users.FindByNameAsync(buyerId);
        if (user is null) throw StudioException.NotFound("no such shopper");
        return user.Email ?? user.UserName ?? buyerId;
    }

    public Task<StudioClientLink?> GetLinkAsync(string buyerId, CancellationToken ct) =>
        _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.BuyerId == buyerId, ct);

    /// <summary>The shopper's linked client; a shopper with none cannot have bookings.</summary>
    public async Task<StudioClientLink> RequireLinkAsync(string buyerId, CancellationToken ct)
    {
        var link = await GetLinkAsync(buyerId, ct);
        if (link is null || link.State != StudioClientLink.Linked)
            throw StudioException.NotFound("this shopper has no studio bookings");
        return link;
    }

    public async Task<StudioClientLink> FindOrCreateAsync(string buyerId, StudioProfile? profile, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var link = await GetLinkAsync(buyerId, ct);
            if (link?.State == StudioClientLink.Linked) return link;

            if (link is null && profile is null)
                throw StudioException.Unprocessable(
                    "this is the shopper's first booking: send the new-client details (homeLocationId, streetAddress, city, state, postalCode, dateOfBirth, mobilePhone, referredBy)");

            var email = await EmailOfAsync(buyerId);
            if (link is null)
            {
                var checkedProfile = await ValidateAsync(profile!, email, ct);
                var claimed = await TryClaimLinkAsync(buyerId);
                if (claimed is not null)
                    return await CreateClientAsync(claimed, checkedProfile, email, ct);
            }

            // Somebody else is creating this shopper's client: wait for it and answer with theirs.
            var settled = await AwaitLinkAsync(buyerId, ct);
            if (settled is not null) return settled;
        }
        throw StudioException.Conflict("the shopper's studio account is still being created; ask again shortly");
    }

    // ---- validation ----------------------------------------------------------------------------

    private sealed record Checked(int HomeLocationId, string First, string Last, string Street, string City, string State,
        string Postal, DateOnly Birth, string Mobile, string Referred);

    private async Task<Checked> ValidateAsync(StudioProfile p, string email, CancellationToken ct)
    {
        string Need(string? v, string name) =>
            string.IsNullOrWhiteSpace(v) ? throw StudioException.BadRequest($"{name} is required for a new studio client") : v.Trim();

        var street = Need(p.StreetAddress ?? p.AddressLine1, "streetAddress");
        var city = Need(p.City, "city");
        var state = Need(p.State, "state");
        var postal = Need(p.PostalCode, "postalCode");
        var mobile = Need(p.MobilePhone, "mobilePhone");
        var referred = Need(p.ReferredBy, "referredBy");
        var birth = p.DateOfBirth ?? p.BirthDate ?? throw StudioException.BadRequest("dateOfBirth is required for a new studio client");
        var location = p.HomeLocationId ?? throw StudioException.BadRequest("homeLocationId is required for a new studio client");
        if (birth > DateOnly.FromDateTime(_mb.UtcNow.UtcDateTime) || birth.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date of birth");

        var locations = await _mb.LocationsAsync(ct);
        if (!locations.Any(l => l.Id == location))
            throw StudioException.BadRequest($"homeLocationId {location} is not one of the studio's locations");
        var referrals = await _mb.ReferralTypesAsync(ct);
        var match = referrals.FirstOrDefault(r => string.Equals(r, referred, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals));

        // The eShop identity has no first/last name: use what the shopper gave, else derive from the account name.
        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(p.FirstName) ? local : p.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(p.LastName) ? "Shopper" : p.LastName.Trim();

        // Anything else this studio insists on that we cannot supply is refused before a claim is taken.
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation",
        };
        var unmet = (await _mb.RequiredFieldsAsync(ct)).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw StudioException.Unprocessable("the studio requires details this app cannot collect yet: " + string.Join(", ", unmet));

        return new Checked(location, first, last, street, city, state, postal, birth, mobile, match);
    }

    // ---- claim ---------------------------------------------------------------------------------

    private async Task<StudioClientLink?> TryClaimLinkAsync(string buyerId)
    {
        var now = DateTime.UtcNow;
        var link = new StudioClientLink { BuyerId = buyerId, State = StudioClientLink.Pending, CreatedUtc = now, UpdatedUtc = now };
        _db.StudioClientLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync();
            return link;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(link).State = EntityState.Detached;
            var existing = await GetLinkAsync(buyerId, CancellationToken.None);
            if (existing is null) throw;
            if (existing.State != StudioClientLink.Linked && DateTime.UtcNow - existing.UpdatedUtc > StalePending)
                await ReleaseLinkAsync(buyerId);   // a claim left by a process that died
            return null;
        }
    }

    private async Task ReleaseLinkAsync(string buyerId)
    {
        var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.BuyerId == buyerId);
        if (row is null) return;
        _db.StudioClientLinks.Remove(row);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { }
        _db.Entry(row).State = EntityState.Detached;
    }

    private async Task<StudioClientLink?> AwaitLinkAsync(string buyerId, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var row = await GetLinkAsync(buyerId, ct);
                if (row is null) return null;
                if (row.State == StudioClientLink.Linked) return row;
                if (DateTime.UtcNow - row.UpdatedUtc > StalePending) { await ReleaseLinkAsync(buyerId); return null; }
                await Task.Delay(250, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw StudioException.Conflict("the shopper's studio account is still being created; ask again shortly");
        }
    }

    // ---- the Mindbody calls ----------------------------------------------------------------------

    private async Task<StudioClientLink> CreateClientAsync(StudioClientLink claim, Checked p, string email, CancellationToken ct)
    {
        try
        {
            // find: the same person may already be a client of the studio
            var found = await FindDuplicateAsync(p.First, p.Last, email, ct);
            if (found is null)
            {
                try
                {
                    found = await AddClientAsync(p, email, ct);
                }
                catch (Exception ex) when (ex is ApiException || StudioMindbody.IsAmbiguous(ex))
                {
                    // The create was refused, or its outcome is unknown: the client may exist now. Re-read by the
                    // same reference (first + last + email) and carry on with what is there.
                    found = await FindDuplicateAsync(p.First, p.Last, email, CancellationToken.None);
                    if (found is null) throw _mb.Translate(ex);
                }
            }

            claim.State = StudioClientLink.Linked;
            claim.MindbodyClientId = found.Value.Id;
            claim.MindbodyUniqueId = found.Value.UniqueId;
            claim.HomeLocationId = p.HomeLocationId;
            claim.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            return claim;
        }
        catch
        {
            // nothing is linked: release the claim so the request can be made again
            await ReleaseLinkAsync(claim.BuyerId);
            throw;
        }
    }

    private async Task<(string Id, long? UniqueId)?> FindDuplicateAsync(string first, string last, string email, CancellationToken ct)
    {
        var r = await _mb.ReadAsync((tok, t) => _mb.Client.ClientApi.GetClientDuplicates(
            new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = tok,
                RequestFirstName = first, RequestLastName = last, RequestEmail = email,
            }, cancellationToken: t), ct);
        var hit = r.ClientDuplicates?.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id)
            && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.FirstName, first, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.LastName, last, StringComparison.OrdinalIgnoreCase));
        return hit is null ? null : (hit.Id!, hit.UniqueId);
    }

    private async Task<(string Id, long? UniqueId)?> AddClientAsync(Checked p, string email, CancellationToken ct)
    {
        var zone = await _mb.ZoneAsync(ct);
        var r = await _mb.CallRawAsync((tok, t) => _mb.Client.ClientApi.AddClient(
            new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = tok,
                Body = new AddClientRequest
                {
                    FirstName = p.First, LastName = p.Last, Email = email,
                    AddressLine1 = p.Street, City = p.City, State = p.State, PostalCode = p.Postal,
                    BirthDate = StudioMindbody.DateParam(p.Birth, zone), MobilePhone = p.Mobile, ReferredBy = p.Referred,
                    HomeLocation = new Location { Id = p.HomeLocationId },
                },
            }, cancellationToken: t), ct);
        if (string.IsNullOrEmpty(r.Client?.Id))
            throw new StudioException(502, "the studio did not return the new client");
        _logger.LogInformation("Created a studio client (status {Status})", r.Status);
        return (r.Client.Id, r.Client.UniqueId);
    }
}
