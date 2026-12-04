using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio client of a shopper: created once, from the eShop identity, at the home location they choose.</summary>
public sealed partial class StudioService
{
    // Mindbody client fields this API fills in for a new client (matched case-insensitively against GetRequiredClientFields).
    private static readonly HashSet<string> SuppliedClientFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "Address", "City", "State", "PostalCode", "BirthDate",
        "MobilePhone", "ReferredBy", "HomeLocation"
    };

    private async Task<bool> TryInsertAsync(object entity, CancellationToken ct)
    {
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // The primary key refused a second claim for the same thing: someone else holds it.
            // (SQL Server raises DbUpdateException; the in-memory provider raises ArgumentException "same key".)
            _db.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>Saves a status transition guarded by the status concurrency token. False when someone else moved the row first.</summary>
    private async Task<bool> TrySaveGuardedAsync(CancellationToken ct)
    {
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

    private async Task ReleaseAsync(object entity)
    {
        try
        {
            _db.Remove(entity);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "A studio claim could not be released; it will be settled as a stale claim");
            _db.ChangeTracker.Clear();
        }
    }

    public async Task<StudioClient> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is { Status: StudioClient.ACTIVE })
                return row;

            if (row is null)
            {
                var claim = await BuildNewClientAsync(userName, details, ct);
                if (!await TryInsertAsync(claim.Row, ct))
                    continue; // lost the race to a concurrent request of the same shopper: pick up its result
                return await CreateStudioClientAsync(claim.Row, claim.Body, ct);
            }

            if (DateTime.UtcNow - row.CreatedUtc < StaleClaimAge)
            {
                // Another request of this shopper (or the app's own resend) is creating the client right now.
                for (var i = 0; i < 10 && row.Status != StudioClient.ACTIVE; i++)
                {
                    await Task.Delay(500, ct);
                    await _db.Entry(row).ReloadAsync(ct);
                }
                if (row.Status == StudioClient.ACTIVE)
                    return row;
                throw new StudioException(409, "Your studio profile is still being created. Please try again in a moment.", TimeSpan.FromSeconds(3));
            }

            // A claim whose creator never finished: settle it (look for the client first, create only if it is not there).
            return await CreateStudioClientAsync(row, null, ct);
        }

        throw new StudioException(409, "Your studio profile is being created. Please try again in a moment.", TimeSpan.FromSeconds(3));
    }

    private async Task<(StudioClient Row, AddClientRequest Body)> BuildNewClientAsync(string userName, StudioClientDetails? d, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var missing = new List<string>();
        if (d.HomeLocationId is not > 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");

        var email = userName.Contains('@') ? userName : d.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@')) missing.Add("email");

        if (missing.Count > 0)
            throw new StudioException(422, "This is your first studio booking, so the studio needs your details. Missing: " + string.Join(", ", missing) + ".");

        if (!StudioTime.TryParseDate(d.DateOfBirth, out var dob) || dob.Year < 1900 || dob > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(422, "dateOfBirth must be a valid past date (yyyy-MM-dd).");

        await GetZoneAsync(ct); // the studio's zone, needed for the date of birth below

        // Reference data the values must come from.
        var locations = await WalkAsync(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((c, token) => c.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization, RequestLimit = limit, RequestOffset = offset
            }, c.Options, token), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw new StudioException(422, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referral = await _gateway.ReadAsync((c, token) => c.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization
        }, c.Options, token), ct);
        var canonicalReferral = referral.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonicalReferral is null)
            throw new StudioException(422, "referredBy must be one of: " + string.Join(", ", referral.ReferralTypes ?? Array.Empty<string>()) + ".");

        var required = await _gateway.ReadAsync((c, token) => c.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization
        }, c.Options, token), ct);
        var unsupplied = (required.RequiredClientFields ?? Array.Empty<string>()).Where(f => !SuppliedClientFields.Contains(f)).ToList();
        if (unsupplied.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unsupplied) + ", which this app cannot collect yet.");

        var (first, last) = ResolveNames(userName, d);
        var row = new StudioClient
        {
            UserName = userName, Status = StudioClient.PENDING, FirstName = first, LastName = last,
            Email = email!, HomeLocationId = d.HomeLocationId!.Value, CreatedUtc = DateTime.UtcNow
        };
        var body = new AddClientRequest
        {
            FirstName = first,
            LastName = last,
            Email = email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = DateFilter(dob),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = canonicalReferral,
            HomeLocation = new Location { Id = d.HomeLocationId }
        };
        return (row, body);
    }

    private static (string First, string Last) ResolveNames(string userName, StudioClientDetails d)
    {
        var first = d.FirstName?.Trim();
        var last = d.LastName?.Trim();
        if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last))
            return (first, last);

        // The JWT carries only the user name: derive a name from it when the shopper did not give one.
        var local = userName.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        first = string.IsNullOrEmpty(first) ? Cap(parts.FirstOrDefault() ?? "Shopper") : first;
        last = string.IsNullOrEmpty(last) ? (parts.Length > 1 ? Cap(parts[^1]) : "Shopper") : last;
        return (Truncate(first, 100), Truncate(last, 100));
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private async Task<ClientDuplicate?> FindDuplicateAsync(StudioClient row, CancellationToken ct)
    {
        var r = await _gateway.ReadAsync((c, token) => c.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization,
            RequestFirstName = row.FirstName, RequestLastName = row.LastName, RequestEmail = row.Email
        }, c.Options, token), ct);
        return r.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id));
    }

    private async Task<StudioClient> ActivateAsync(StudioClient row, string mindbodyId, long? uniqueId, CancellationToken ct)
    {
        row.Status = StudioClient.ACTIVE;
        row.MindbodyClientId = mindbodyId;
        row.MindbodyUniqueId = uniqueId;
        await _db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>Claim -> (look for an existing client) -> AddClient -> record. Never creates a second Mindbody client for one shopper.</summary>
    private async Task<StudioClient> CreateStudioClientAsync(StudioClient row, AddClientRequest? body, CancellationToken ct)
    {
        ClientDuplicate? existing;
        try
        {
            existing = await FindDuplicateAsync(row, ct);
        }
        catch (StudioException)
        {
            await ReleaseAsync(row); // nothing was written to Mindbody yet: free the claim so a retry starts clean
            throw;
        }
        if (existing is not null)
        {
            _logger.LogInformation("Studio client for {User} already exists in Mindbody; linking it", row.UserName);
            return await ActivateAsync(row, existing.Id!, existing.UniqueId, ct);
        }

        body ??= new AddClientRequest
        {
            FirstName = row.FirstName, LastName = row.LastName, Email = row.Email,
            HomeLocation = new Location { Id = row.HomeLocationId }
        };

        try
        {
            var resp = await _gateway.WriteAsync((c, token) => c.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization, Body = body
            }, c.Options, token), ct);
            if (string.IsNullOrEmpty(resp.Client?.Id))
                throw new StudioUnknownOutcomeException("AddClient returned no client id.");
            _logger.LogInformation("Studio client created for {User}", row.UserName);
            return await ActivateAsync(row, resp.Client.Id!, resp.Client.UniqueId, ct);
        }
        catch (StudioRefusedException)
        {
            await ReleaseAsync(row); // Mindbody refused: nothing was created, free the claim
            throw;
        }
        catch (StudioUnknownOutcomeException)
        {
            // The connection failed: the client may exist. Look for it before answering.
            _gateway.GrantReconcileBudget();
            ClientDuplicate? found = null;
            try { found = await FindDuplicateAsync(row, ct); } catch (StudioException) { /* still unknown */ }
            if (found is not null)
                return await ActivateAsync(row, found.Id!, found.UniqueId, ct);
            // Keep the claim: the next request settles it through FindDuplicateAsync before ever calling AddClient again.
            throw new StudioException(503, "The studio did not confirm your profile. Please try again.", TimeSpan.FromSeconds(3));
        }
        catch (StudioException)
        {
            await ReleaseAsync(row); // the call was never made (staff login / configuration problem)
            throw;
        }
    }
}
