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
using MindbodyPublicApi;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; sent with the shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
}

/// <summary>
/// Resolves an eShop identity to its Mindbody client. A client is created once per identity: the primary key of
/// <see cref="StudioClientLink"/> is the claim, taken before <c>AddClient</c> is called.
/// </summary>
public class StudioClientService
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly StudioReferenceData _reference;
    private readonly StudioCatalog _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;
    private readonly string _owner = Guid.NewGuid().ToString("N");

    public StudioClientService(CatalogContext db, MindbodyPublicApiClient client, MindbodyGateway gateway,
        StudioReferenceData reference, StudioCatalog catalog, UserManager<ApplicationUser> users, ILogger<StudioClientService> logger)
    {
        _db = db;
        _client = client;
        _gateway = gateway;
        _reference = reference;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    public static string IdentityKey(string userName) => userName.Trim().ToUpperInvariant();

    /// <summary>The Mindbody client id of the shopper; creates the client from <paramref name="details"/> when allowed.</summary>
    public async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, bool allowCreate, CancellationToken ct)
    {
        var key = IdentityKey(userName);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityKey == key, ct);
            if (link is { State: StudioClientLink.Complete, MindbodyClientId: not null })
                return link.MindbodyClientId;

            if (link is not null)
            {
                if (link.LeaseUntilUtc > DateTime.UtcNow)
                {
                    // Another request is creating this client right now: wait for its result.
                    await Task.Delay(Poll, ct);
                    continue;
                }
                // Its creator vanished. Take the claim over (only one taker wins the delete) and reconcile first.
                if (!await TryDeleteLinkAsync(link)) continue;
            }

            var email = await GetEmailAsync(userName);

            if (!allowCreate)
            {
                // Shopper not yet linked and we must not create: link to a client the studio already holds.
                var existing = await FindExistingAsync(null, null, email, ct);
                if (existing is null)
                    throw new StudioException(404, "This shopper is not a client of the studio yet. They become one with their first booking.");
                if (!await TryInsertLinkAsync(key, existing, 0)) continue;
                return existing;
            }

            if (details is null)
                throw new StudioException(400,
                    "This is your first studio booking: please also give firstName, lastName, homeLocationId, streetAddress, city, state, postalCode, dateOfBirth, mobilePhone and howHeard.");

            var checkedDetails = await ValidateAsync(details, ct);

            // Claim: insert-or-fail on the primary key.
            var pending = new StudioClientLink
            {
                IdentityKey = key, State = StudioClientLink.Pending, OwnerId = _owner,
                HomeLocationId = checkedDetails.HomeLocationId, LeaseUntilUtc = DateTime.UtcNow + Lease,
            };
            if (!await TryAddAsync(pending)) continue; // someone else claimed it: loop and wait for their result

            try
            {
                // The studio may already hold this person (an earlier attempt, another instance, the front desk).
                var clientId = await FindExistingAsync(checkedDetails.FirstName, checkedDetails.LastName, email, ct)
                               ?? await CreateAsync(checkedDetails, email, ct);
                await CompleteLinkAsync(key, clientId);
                return clientId;
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                // AddClient may have landed. Re-read before giving up (here, in the failing write's own catch).
                string? found = null;
                var readOk = true;
                try { found = await FindExistingAsync(checkedDetails.FirstName, checkedDetails.LastName, email, ct); }
                catch (StudioException) { readOk = false; }

                if (found is not null)
                {
                    await CompleteLinkAsync(key, found);
                    return found;
                }
                if (readOk) await ReleaseLinkAsync(key);
                // else: the claim stays Pending; once its lease lapses the next request reconciles first.
                throw;
            }
            catch
            {
                await ReleaseLinkAsync(key);
                throw;
            }
        }
    }

    // ---- reads ---------------------------------------------------------------------------------------

    public async Task<string?> GetEmailAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@')) email = userName;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(400, "The shopper has no email address on file; the studio needs one.");
        return email.Trim();
    }

    private async Task<string?> FindExistingAsync(string? first, string? last, string? email, CancellationToken ct)
    {
        if (email is null) return null;
        if (first is not null && last is not null)
        {
            // A first+last+email match is exact (case-insensitive): one page is enough.
            var dup = await _gateway.StaffAsync("GetClientDuplicates", (token, c) => _client.ClientApi.GetClientDuplicates(
                new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
                {
                    SiteId = _reference.SiteId, Authorization = token, RequestFirstName = first, RequestLastName = last,
                    RequestEmail = email,
                }, cancellationToken: c), ct);
            var match = (dup.ClientDuplicates ?? []).FirstOrDefault(d =>
                string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase) && d.Id is not null);
            if (match is not null) return match.Id;
        }

        var all = 0;
        for (var page = 0; page < StudioReferenceData.PageGuard; page++)
        {
            var offset = all;
            var response = await _gateway.StaffAsync("GetClients", (token, c) => _client.ClientApi.GetClients(
                new MindbodyPublicApi.Requests.ClientApi.GetClientsOperationRequest
                {
                    SiteId = _reference.SiteId, Authorization = token, RequestSearchText = email, RequestOffset = offset,
                }, cancellationToken: c), ct);
            var items = response.Clients ?? [];
            all += items.Count;
            var hit = items.FirstOrDefault(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase) && x.Id is not null);
            if (hit is not null) return hit.Id;
            if (items.Count == 0 || all >= (response.PaginationResponse?.TotalResults ?? 0)) return null;
        }
        throw new StudioException(503, "The studio's client list could not be searched completely.");
    }

    private record Checked(string FirstName, string LastName, int HomeLocationId, string Street, string City, string State,
        string PostalCode, DateOnly BirthDate, string Mobile, string ReferredBy);

    private async Task<Checked> ValidateAsync(StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need(d.FirstName, "firstName"); Need(d.LastName, "lastName");
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need(d.StreetAddress, "streetAddress"); Need(d.City, "city"); Need(d.State, "state");
        Need(d.PostalCode, "postalCode"); Need(d.DateOfBirth, "dateOfBirth"); Need(d.MobilePhone, "mobilePhone"); Need(d.HowHeard, "howHeard");
        if (missing.Count > 0)
            throw new StudioException(400, "Missing details for a first booking: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(d.DateOfBirth!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob) ||
            dob > DateOnly.FromDateTime(DateTime.UtcNow) || dob < new DateOnly(1900, 1, 1))
            throw new StudioException(400, "dateOfBirth must be a past date such as 1990-04-23.");

        var mobile = d.MobilePhone!.Trim();
        if (mobile.Count(char.IsDigit) < 7 || mobile.Any(ch => !(char.IsDigit(ch) || " +-().".Contains(ch))))
            throw new StudioException(400, "mobilePhone is not a valid phone number.");

        await _catalog.EnsureLocationAsync(d.HomeLocationId!.Value, ct);

        var referrals = await _reference.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "howHeard must be one of: " + string.Join(", ", referrals) + ".");

        var required = await _reference.GetRequiredClientFieldsAsync(ct);
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "Address", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var uncollectable = required.Where(r => !collected.Contains(r.Replace(" ", ""))).ToList();
        if (uncollectable.Count > 0)
            throw new StudioException(422, "The studio also requires " + string.Join(", ", uncollectable) + ", which this app cannot collect yet.");

        return new Checked(d.FirstName!.Trim(), d.LastName!.Trim(), d.HomeLocationId.Value, d.StreetAddress!.Trim(), d.City!.Trim(),
            d.State!.Trim(), d.PostalCode!.Trim(), dob, mobile, referral);
    }

    private async Task<string> CreateAsync(Checked d, string? email, CancellationToken ct)
    {
        try
        {
            var response = await _gateway.StaffAsync("AddClient", (token, c) => _client.ClientApi.AddClient(
                new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                {
                    SiteId = _reference.SiteId,
                    Authorization = token,
                    Body = new AddClientRequest
                    {
                        FirstName = d.FirstName,
                        LastName = d.LastName,
                        Email = email,
                        AddressLine1 = d.Street,
                        City = d.City,
                        State = d.State,
                        PostalCode = d.PostalCode,
                        BirthDate = StudioTime.DateArg(d.BirthDate),
                        MobilePhone = d.Mobile,
                        ReferredBy = d.ReferredBy,
                        HomeLocation = new Location { Id = d.HomeLocationId },
                        SendAccountEmails = false,
                        SendScheduleEmails = false,
                        SendPromotionalEmails = false,
                    },
                }, cancellationToken: c), ct);
            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(502, "The studio did not confirm the new client.", true);
            if (response.Status == "PartialSuccess")
                _logger.LogWarning("Mindbody AddClient answered PartialSuccess for client {ClientId}", id);
            return id;
        }
        catch (StudioException ex) when (ex.StatusCode is 400 or 409 && !ex.OutcomeUnknown)
        {
            // Refused because the client exists (a request slipped in between lookup and create)? Then the work is done.
            var existing = await FindExistingAsync(d.FirstName, d.LastName, email, ct);
            if (existing is not null) return existing;
            throw;
        }
    }

    // ---- claim store ---------------------------------------------------------------------------------

    private async Task<bool> TryAddAsync(StudioClientLink link)
    {
        _db.StudioClientLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused because the key exists (SQL Server: DbUpdateException; the in-memory store throws its own type).
            _db.Entry(link).State = EntityState.Detached;
            if (await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.IdentityKey == link.IdentityKey)) return false;
            throw;
        }
    }

    private async Task<bool> TryInsertLinkAsync(string key, string clientId, int home) =>
        await TryAddAsync(new StudioClientLink
        {
            IdentityKey = key, State = StudioClientLink.Complete, MindbodyClientId = clientId, HomeLocationId = home,
            OwnerId = _owner, LeaseUntilUtc = DateTime.UtcNow,
        });

    private async Task<bool> TryDeleteLinkAsync(StudioClientLink stale)
    {
        _db.ChangeTracker.Clear();
        _db.StudioClientLinks.Remove(new StudioClientLink { IdentityKey = stale.IdentityKey, State = stale.State, OwnerId = stale.OwnerId });
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task CompleteLinkAsync(string key, string clientId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstAsync(l => l.IdentityKey == key, CancellationToken.None);
        row.State = StudioClientLink.Complete;
        row.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseLinkAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.IdentityKey == key && l.OwnerId == _owner, CancellationToken.None);
        if (row is null) return;
        _db.StudioClientLinks.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }
}
