using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Turns an eShop identity into a Mindbody client, once. The row in <c>StudioClients</c> (primary key =
/// the identity) is the claim: it is written before <c>AddClient</c> is called, so two first bookings
/// (or an app retry) cannot create two clients.
/// </summary>
public class StudioClientService
{
    private static readonly TimeSpan WaitFor = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private readonly CatalogContext _db;
    private readonly StudioGateway _gateway;
    private readonly StudioReference _reference;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, StudioGateway gateway, StudioReference reference,
        UserManager<ApplicationUser> users, ILogger<StudioClientService> logger)
    {
        _db = db;
        _gateway = gateway;
        _reference = reference;
        _users = users;
        _logger = logger;
    }

    public sealed record Shopper(string Key, string Email, string UserName);

    /// <summary>The shopper behind a JWT user name (or, for staff, a shopper named in a request).</summary>
    public async Task<Shopper?> FindShopperAsync(string nameOrEmail)
    {
        if (string.IsNullOrWhiteSpace(nameOrEmail)) return null;
        var user = await _users.FindByNameAsync(nameOrEmail) ?? await _users.FindByEmailAsync(nameOrEmail);
        if (user?.UserName is null) return null;
        return new Shopper(Key(user.UserName), user.Email ?? user.UserName, user.UserName);
    }

    public static string Key(string userName) => userName.Trim().ToLowerInvariant();

    /// <summary>The shopper's studio client, if they already have a finished one.</summary>
    public async Task<StudioClient?> GetActiveAsync(string key)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.IdentityKey == key);
        return row is { State: StudioClientState.Active } ? row : null;
    }

    /// <summary>The shopper's studio client; created at Mindbody on the first call.</summary>
    public async Task<StudioClient> EnsureClientAsync(Shopper shopper, NewStudioClientDetails? details)
    {
        var existing = await _db.StudioClients.FirstOrDefaultAsync(c => c.IdentityKey == shopper.Key);
        if (existing is { State: StudioClientState.Active }) return existing;
        if (existing is not null) return await WaitForClientAsync(shopper);

        // Everything the studio asks is checked BEFORE the claim, so a bad request leaves nothing behind.
        var plan = await PrepareAsync(shopper, details);

        var claim = new StudioClient { IdentityKey = shopper.Key, HomeLocationId = plan.HomeLocation.Id!.Value, State = StudioClientState.Creating };
        _db.StudioClients.Add(claim);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // the store refused a second claim (the in-memory store throws ArgumentException)
        {
            // someone else holds the claim for this shopper: wait for their result
            _db.Entry(claim).State = EntityState.Detached;
            return await WaitForClientAsync(shopper);
        }

        return await CreateAtMindbodyAsync(claim, shopper, plan);
    }

    // ------------------------------------------------------------------ create

    private async Task<StudioClient> CreateAtMindbodyAsync(StudioClient claim, Shopper shopper, AddClientRequest plan)
    {
        try
        {
            var response = await _gateway.CallAsync("AddClient", (auth, ct) => _gateway.Client.ClientApi.AddClient(
                new AddClientOperationRequest { SiteId = _gateway.SiteId, Authorization = auth, Body = plan }, cancellationToken: ct), write: true);

            // "PartialSuccess": the client exists even though a part failed; never run AddClient again
            if (string.IsNullOrEmpty(response.Client?.Id))
                throw new StudioException(503, "The studio did not confirm the new client.", outcomeUnknown: true);
            return await ActivateAsync(claim, response.Client!.Id!);
        }
        catch (StudioException ex)
        {
            // Settle the outcome here, before returning: the client may exist even though we did not hear so.
            var found = await TryFindByEmailAsync(shopper.Email, plan);
            if (found is not null)
            {
                _logger.LogWarning("studio client for {Key} adopted after AddClient failed ({Status})", claim.IdentityKey, ex.Status);
                return await ActivateAsync(claim, found.Value.Id);
            }
            if (found is null && !_lookupFailed)
                await ReleaseAsync(claim);            // read worked and there is no client: nothing was created
            // lookup failed too: the claim stays in Creating so the next call settles it
            throw;
        }
    }

    private bool _lookupFailed;

    private async Task<(string Id, long? UniqueId)?> TryFindByEmailAsync(string email, AddClientRequest plan)
    {
        _lookupFailed = false;
        try
        {
            var r = await _gateway.CallAsync("GetClients", (auth, ct) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestSearchText = email,
                RequestLimit = 25,
            }, cancellationToken: ct));
            var matches = (r.Clients ?? []).Where(c =>
                string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.FirstName?.Trim(), plan.FirstName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.LastName?.Trim(), plan.LastName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(c.Id)).ToList();
            if (matches.Count == 1) return (matches[0].Id!, matches[0].UniqueId);
            if (matches.Count > 1)
            {
                _lookupFailed = true; // ambiguous: leave the claim for an operator
                _logger.LogError("studio client lookup for a new shopper is ambiguous ({Count} matches)", matches.Count);
            }
            return null;
        }
        catch (StudioException)
        {
            _lookupFailed = true;
            return null;
        }
    }

    private async Task<StudioClient> ActivateAsync(StudioClient claim, string mindbodyId)
    {
        var tracked = await _db.StudioClients.FirstAsync(c => c.IdentityKey == claim.IdentityKey);
        tracked.MindbodyClientId = mindbodyId;
        tracked.State = StudioClientState.Active;
        tracked.Version++;
        await _db.SaveChangesAsync();
        return tracked;
    }

    private async Task ReleaseAsync(StudioClient claim)
    {
        try
        {
            var tracked = await _db.StudioClients.FirstOrDefaultAsync(c => c.IdentityKey == claim.IdentityKey);
            if (tracked is { State: StudioClientState.Creating })
            {
                _db.StudioClients.Remove(tracked);
                await _db.SaveChangesAsync();
            }
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "could not release studio client claim");
        }
    }

    // ------------------------------------------------------------------ wait for the other caller

    private async Task<StudioClient> WaitForClientAsync(Shopper shopper)
    {
        var until = DateTime.UtcNow + WaitFor;
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.IdentityKey == shopper.Key);
            if (row is null) throw StudioException.Conflict("Setting up the studio account did not finish; please try again.");
            if (row.State == StudioClientState.Active) return row;
            if (DateTime.UtcNow >= until || _gateway.OutOfTime) break;
            await Task.Delay(300, _gateway.Deadline);
        }

        var stale = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.IdentityKey == shopper.Key);
        if (stale.State == StudioClientState.Active) return stale;
        if (DateTime.UtcNow - stale.CreatedUtc < StaleClaim)
            throw StudioException.Conflict("Your studio account is being set up; please try again in a moment.");

        // the creating request is long gone: see whether Mindbody did create the client
        var probe = new AddClientRequest { FirstName = NameParts(shopper.Email).First, LastName = NameParts(shopper.Email).Last };
        var found = await TryFindByEmailAsync(shopper.Email, probe);
        if (found is null)
        {
            if (!_lookupFailed) await ReleaseAsync(stale);
            throw StudioException.Conflict("Setting up the studio account did not finish; please try again.");
        }
        return await ActivateAsync(stale, found.Value.Id);
    }

    // ------------------------------------------------------------------ validation of first-booking details

    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy",
        "Email", "FirstName", "LastName", "HomeLocation",
    };

    private async Task<AddClientRequest> PrepareAsync(Shopper shopper, NewStudioClientDetails? d)
    {
        var zone = await _reference.GetZoneAsync();
        var missing = new List<string>();
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d?.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d?.PostalCode)) missing.Add("postalCode");
        if (d?.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d?.HowHeard)) missing.Add("howHeard");
        if (missing.Count > 0 || d is null)
            throw StudioException.Unprocessable("This is your first booking, so the studio needs your details in 'newClient': missing " + string.Join(", ", missing) + ".");

        if (d.DateOfBirth!.Value >= DateOnly.FromDateTime(DateTime.UtcNow) || d.DateOfBirth.Value.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth must be a date in the past.");
        if (d.MobilePhone!.Count(char.IsDigit) < 7)
            throw StudioException.BadRequest("mobilePhone is not a phone number.");

        var locations = await _reference.GetLocationsAsync();
        var home = locations.Items.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (home is null)
        {
            if (!locations.IsComplete) throw StudioException.Unavailable("The studio's locations could not be listed completely.");
            throw StudioException.BadRequest("homeLocationId " + d.HomeLocationId + " is not a studio location; choose one of: " +
                string.Join(", ", locations.Items.Select(l => l.Id + " (" + l.Name + ")")) + ".");
        }

        var referrals = await _reference.GetReferralTypesAsync();
        var referral = referrals.Items.FirstOrDefault(r => string.Equals(r, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("howHeard '" + d.HowHeard + "' is not one the studio knows; choose one of: " + string.Join(", ", referrals.Items) + ".");

        var (first, last) = (d.FirstName?.Trim(), d.LastName?.Trim());
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(last))
        {
            var derived = NameParts(shopper.Email);
            first = string.IsNullOrEmpty(first) ? derived.First : first;
            last = string.IsNullOrEmpty(last) ? derived.Last : last;
        }
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(last))
            throw StudioException.Unprocessable("The studio needs a first and a last name: give firstName and lastName in 'newClient'.");

        var required = await _reference.GetRequiredClientFieldsAsync();
        var unsupported = required.Items.Where(f => !Supported.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("The studio also requires details this app does not collect: " + string.Join(", ", unsupported) + ".");

        var indexes = await _reference.GetRequiredClientIndexesAsync();
        var requiredIndexes = indexes.Items.Where(i => i.RequiredBusinessMode == true).Select(i => i.Name).ToList();
        if (requiredIndexes.Count > 0)
            throw StudioException.Unprocessable("The studio requires client details this app does not collect: " + string.Join(", ", requiredIndexes) + ".");

        return new AddClientRequest
        {
            FirstName = first,
            LastName = last,
            Email = shopper.Email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = StudioReference.DateRequest(d.DateOfBirth.Value, zone),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = home.Id },
        };
    }

    /// <summary>A first and last name taken from the e-mail's local part, never invented: one token gives no last name.</summary>
    public static (string First, string Last) NameParts(string email)
    {
        var local = email.Split('@')[0];
        var tokens = Regex.Split(local, @"[._\-+]+").Where(t => t.Length > 0 && !t.All(char.IsDigit)).ToList();
        if (tokens.Count < 2) return (tokens.Count == 1 ? Cap(tokens[0]) : "", "");
        return (Cap(tokens[0]), string.Join(" ", tokens.Skip(1).Select(Cap)));

        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
    }
}
