using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Who is booking: the key the app stores bookings under (the JWT user name) and the email the studio client is created with.</summary>
public sealed record StudioShopper(string Id, string? Email);

/// <summary>The details the studio asks of every new client, given with the shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

/// <summary>
/// Makes sure a shopper is a client of the studio: created once from the eShop identity, at the home location
/// chosen at the first booking. The primary key of <see cref="StudioClientLink"/> is the claim that stops a
/// second creation, whether it comes from a retry or from a second app instance.
/// </summary>
public sealed class StudioClientService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private readonly AppIdentityDbContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly StudioReference _reference;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(AppIdentityDbContext db, MindbodyGateway gateway, StudioReference reference, ILogger<StudioClientService> logger)
    {
        _db = db;
        _gateway = gateway;
        _reference = reference;
        _logger = logger;
    }

    /// <summary>The studio client id of a shopper who already has one, else null.</summary>
    public async Task<string?> FindClientIdAsync(string userId, CancellationToken ct) =>
        (await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId && l.Completed, ct))?.MindbodyClientId;

    public async Task<StudioClientLink> EnsureClientAsync(StudioShopper user, StudioClientDetails? details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
            if (link is { Completed: true }) return link;

            if (link is not null)
            {
                var settled = await SettlePendingAsync(link, user, ct);
                if (settled is not null) return settled;
                continue; // the stale claim was released; start again
            }

            var input = await ValidateAsync(user, details, ct);

            // The claim: a second insert for this user is refused by the primary key, before Mindbody is called.
            _db.StudioClientLinks.Add(new StudioClientLink { UserId = user.Id, HomeLocationId = input.HomeLocationId, Completed = false });
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                continue; // someone else holds the claim; read it
            }

            return await CreateAsync(user, input, ct);
        }
        throw StudioException.Conflict("Your studio profile is being created. Please try again in a moment.");
    }

    private sealed record Input(int HomeLocationId, string FirstName, string LastName, string Email, StudioClientDetails Details);

    private async Task<Input> ValidateAsync(StudioShopper user, StudioClientDetails? d, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("Your first booking must include the studio's new-client details. Missing: " + string.Join(", ", missing) + ".");

        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.Unprocessable("Your account has no email address, which the studio needs to create your profile.");
        if (d.DateOfBirth!.Value >= DateOnly.FromDateTime(DateTime.UtcNow) || d.DateOfBirth.Value.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date of birth.");

        var locations = await _reference.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != d.HomeLocationId))
        {
            var offered = string.Join(", ", locations.Where(l => l.Id is not null).Select(l => $"{l.Id} ({l.Name})"));
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations: {offered}.");
        }

        var referrals = await _reference.GetReferralTypesAsync(ct);
        if (!referrals.Contains(d.ReferredBy!, StringComparer.Ordinal))
            throw StudioException.BadRequest($"referredBy must be one of: {string.Join(", ", referrals)}.");

        // Everything the studio requires of a client must be something this request supplies.
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unsupported = (await _reference.GetRequiredClientFieldsAsync(ct)).Where(f => !supplied.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("The studio requires client details this app cannot supply: " + string.Join(", ", unsupported) + ".");

        // The eShop identity holds no name; use what the shopper gave, else derive from the account's email.
        var email = user.Email!;
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? email.Split('@')[0] : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "eShopOnWeb" : d.LastName.Trim();
        return new Input(d.HomeLocationId!.Value, first, last, email, d);
    }

    private async Task<StudioClientLink> CreateAsync(StudioShopper user, Input input, CancellationToken ct)
    {
        var d = input.Details;
        try
        {
            var response = await _gateway.CallAsync("AddClient", token => _gateway.Client.ClientApi.AddClient(
                new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new MindbodyPublicApi.Models.AddClientRequest
                    {
                        FirstName = input.FirstName,
                        LastName = input.LastName,
                        Email = input.Email,
                        AddressLine1 = d.StreetAddress!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        BirthDate = new DateTimeOffset(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = d.ReferredBy,
                        HomeLocation = new MindbodyPublicApi.Models.Location { Id = input.HomeLocationId },
                    },
                }, MindbodyGateway.NoRetry, ct), ct);

            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new StudioException(502, "The studio did not return the new client.", outcomeUnknown: true);
            return await CompleteAsync(user.Id, id, ct);
        }
        catch (StudioException ex)
        {
            // Refused, or outcome unknown: either way the client may exist, so look for it by email.
            string? found;
            try
            {
                found = await FindDuplicateAsync(input.Email, ct);
            }
            catch (StudioException)
            {
                if (!ex.OutcomeUnknown) await ReleaseAsync(user.Id);
                throw; // unknown outcome: the claim stays pending and the next attempt settles it
            }

            if (found is not null)
            {
                _logger.LogInformation("Adopted the existing studio client for user {UserId}", user.Id);
                return await CompleteAsync(user.Id, found, ct);
            }
            await ReleaseAsync(user.Id); // confirmed: no client was created
            throw;
        }
    }

    private async Task<StudioClientLink?> SettlePendingAsync(StudioClientLink link, StudioShopper user, CancellationToken ct)
    {
        for (var i = 0; i < 16; i++)
        {
            await Task.Delay(500, ct);
            var now = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
            if (now is null) return null;
            if (now.Completed) return now;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.Conflict("Your studio profile is being created. Please try again in a moment.");

        var found = await FindDuplicateAsync(user.Email, ct);
        if (found is not null) return await CompleteAsync(user.Id, found, ct);

        if (DateTime.UtcNow - link.CreatedUtc > StaleClaim)
        {
            await ReleaseAsync(user.Id); // the creating request is gone and nothing was created
            return null;
        }
        throw StudioException.Conflict("Your studio profile is being created. Please try again in a moment.");
    }

    private async Task<string?> FindDuplicateAsync(string email, CancellationToken ct)
    {
        var (items, _) = await MindbodyGateway.PageAllAsync<MindbodyPublicApi.Models.ClientDuplicate>((offset, limit) =>
            _gateway.CallAsync("GetClientDuplicates", async token =>
            {
                var r = await _gateway.Client.ClientApi.GetClientDuplicates(new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestEmail = email,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return ((IReadOnlyList<MindbodyPublicApi.Models.ClientDuplicate>?)r.ClientDuplicates, (int?)null);
            }, ct), 3);
        return items.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id) && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<StudioClientLink> CompleteAsync(string userId, string mindbodyClientId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstAsync(l => l.UserId == userId, ct);
        row.MindbodyClientId = mindbodyClientId;
        row.Completed = true;
        await _db.SaveChangesAsync(ct);
        _db.Entry(row).State = EntityState.Detached;
        return row;
    }

    private async Task ReleaseAsync(string userId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserId == userId && !l.Completed);
        if (row is null) return;
        _db.StudioClientLinks.Remove(row);
        await _db.SaveChangesAsync();
    }
}
