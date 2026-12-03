using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Finds or creates the studio client of an eShop identity, once.</summary>
public class StudioClientService
{
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _mb;
    private readonly StudioLookups _lookups;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway mb,
        StudioLookups lookups, TimeProvider time, ILogger<StudioClientService> logger)
    {
        _db = db;
        _users = users;
        _mb = mb;
        _lookups = lookups;
        _time = time;
        _logger = logger;
    }

    public async Task<StudioClient?> FindReadyAsync(string userName, CancellationToken ct)
    {
        var key = StudioStore.Normalize(userName);
        return await _db.StudioClients.AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserName == key && c.Status == StudioClient.Ready, ct);
    }

    /// <summary>
    /// Claim (insert of the primary key) -> Mindbody calls -> record the result on the claim.
    /// A second identical request waits for the first and gets the same client.
    /// </summary>
    public async Task<StudioClient> EnsureAsync(string userName, ClientDetails? details, CancellationToken ct)
    {
        var key = StudioStore.Normalize(userName);
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == key, ct);
            if (row is { Status: StudioClient.Ready }) return row;

            if (row == null)
            {
                var claim = await BuildClaimAsync(key, userName, details, ct);   // validates before anything is claimed
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);   // the claim write
                }
                catch (Exception ex) when (StudioStore.IsDuplicate(ex))
                {
                    // someone else holds the claim: wait for what they settle
                    _db.ChangeTracker.Clear();
                    await WaitAsync(ct);
                    continue;
                }

                try
                {
                    await CreateAtMindbodyAsync(claim, details!, ct);   // the SDK calls, then the result is recorded
                    return claim;
                }
                catch
                {
                    await ReleaseAsync(key);
                    throw;
                }
            }

            // pending and held by another request
            if (_time.GetUtcNow().UtcDateTime - row.ClaimedAtUtc > StudioStore.StaleAfter)
            {
                _logger.LogWarning("Taking over a stale client claim");
                await ReleaseAsync(key);
                continue;
            }
            await WaitAsync(ct);
        }
    }

    private static async Task WaitAsync(CancellationToken ct)
    {
        try { await Task.Delay(StudioStore.PollInterval, ct); }
        catch (OperationCanceledException)
        {
            throw StudioException.Conflict("in_progress", "Your studio client is still being created; try again shortly.");
        }
    }

    private async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == key && c.Status == StudioClient.Pending, CancellationToken.None);
        if (row == null) return;
        _db.StudioClients.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private async Task<StudioClient> BuildClaimAsync(string key, string userName, ClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        d ??= new ClientDetails();
        if (string.IsNullOrWhiteSpace(d.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(d.LastName)) missing.Add("lastName");
        if (d.HomeLocationId == null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate == null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.Unprocessable("client_details_required",
                "A first booking needs the studio's client details. Missing: " + string.Join(", ", missing) + ".");

        if (d.BirthDate!.Value >= DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw StudioException.Unprocessable("invalid_birth_date", "birthDate must be in the past.");

        var user = await _users.FindByNameAsync(userName);
        if (user == null) throw StudioException.NotFound("That shopper does not exist.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.Unprocessable("email_required", "The account has no email address, which the studio needs.");

        var locations = await _lookups.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.Unprocessable("unknown_location", "homeLocationId is not one of the studio's locations.");

        var referrals = await _lookups.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw StudioException.Unprocessable("unknown_referral",
                "referredBy must be one of: " + string.Join(", ", referrals) + ".");
        d.ReferredBy = referral;

        // anything else the site insists on that this app cannot collect would be refused by Mindbody
        var required = await _lookups.GetRequiredClientFieldsAsync(ct);
        var collectable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "Address", "City", "State", "PostalCode", "MobilePhone", "ReferredBy" };
        var cannot = required.Where(r => !collectable.Contains(r)).ToList();
        if (cannot.Count > 0)
            throw StudioException.Unprocessable("studio_requires_more",
                "The studio also requires: " + string.Join(", ", cannot) + ", which this app cannot collect yet.");

        return new StudioClient
        {
            UserName = key,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = user.Email!,
            HomeLocationId = d.HomeLocationId!.Value,
            Status = StudioClient.Pending,
            ClaimedAtUtc = _time.GetUtcNow().UtcDateTime,
        };
    }

    private async Task CreateAtMindbodyAsync(StudioClient claim, ClientDetails d, CancellationToken ct)
    {
        // find first: the studio may already know this person
        var id = await FindDuplicateAsync(claim, ct);
        if (id == null)
        {
            try
            {
                var resp = await _mb.WriteAsync((tok, o, c) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    Body = new AddClientRequest
                    {
                        FirstName = claim.FirstName,
                        LastName = claim.LastName,
                        Email = claim.Email,
                        AddressLine1 = d.AddressLine1!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        BirthDate = StudioTime.DateFilter(d.BirthDate!.Value),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = d.ReferredBy,
                        HomeLocation = new Location { Id = claim.HomeLocationId },
                        SendAccountEmails = true,
                        SendScheduleEmails = true,
                        SendPromotionalEmails = false,
                    },
                }, o, c), ct);
                id = resp.Client?.Id;
            }
            catch (Exception ex) when (ex is StudioException { StatusCode: 422 or 409 or 503 } || ex is OperationCanceledException)
            {
                // refused because it exists now, or the answer was lost: look again by the same reference
                id = await FindDuplicateAsync(claim, CancellationToken.None);
                if (id == null) throw;
                _logger.LogInformation("Adopted a studio client found after a refused or unconfirmed create");
            }
            if (id == null) id = await FindDuplicateAsync(claim, ct);   // PartialSuccess: the client exists
            if (id == null) throw new StudioException(503, "upstream_unavailable", "The studio did not confirm the new client.");
        }

        claim.MindbodyClientId = id;
        claim.Status = StudioClient.Ready;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (StudioStore.IsDuplicate(ex))
        {
            _db.ChangeTracker.Clear();
            throw StudioException.Conflict("client_in_use", "That studio client already belongs to another account.");
        }
    }

    private async Task<string?> FindDuplicateAsync(StudioClient c, CancellationToken ct)
    {
        var (items, _, truncated) = await _mb.PagedAsync<ClientDuplicate>(async (tok, limit, offset, cc) =>
        {
            var r = await _mb.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestFirstName = c.FirstName,
                RequestLastName = c.LastName,
                RequestEmail = c.Email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.ClientDuplicates, r.PaginationResponse?.TotalResults);
        }, 5, ct);
        var match = items.FirstOrDefault(i => string.Equals(i.Email, c.Email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.FirstName, c.FirstName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.LastName, c.LastName, StringComparison.OrdinalIgnoreCase)) ?? items.FirstOrDefault();
        if (match == null && truncated) throw new StudioException(503, "upstream_incomplete", "The studio's client list could not be read completely.");
        return match?.Id;
    }
}
