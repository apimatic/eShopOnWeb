using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client, given with the shopper's first booking.</summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

/// <summary>
/// A signed-in shopper is a studio client, created once from their eShop identity at the home
/// location they choose when they first book. The row in StudioClients is the claim: its primary
/// key refuses a second creation for the same shopper.
/// </summary>
public class StudioClientService
{
    public static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(40);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, MindbodyGateway gateway, TimeProvider time, ILogger<StudioClientService> logger)
    {
        _db = db;
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    public static string ShopperKey(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new StudioException(401, "not_signed_in", "The caller's identity is missing from the token.");
        return userName.Trim().ToLowerInvariant();
    }

    /// <summary>The Mindbody client id of an existing studio client; never creates one.</summary>
    public async Task<string?> FindClientIdAsync(string shopperKey, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == shopperKey, ct);
        return row is { State: StudioClientState.Ready } ? row.MindbodyClientId : null;
    }

    /// <summary>The caller's studio client, created on the first booking.</summary>
    public async Task<string> EnsureClientAsync(string shopperKey, int? homeLocationId, StudioProfile? profile, CancellationToken ct)
    {
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == shopperKey, ct);
        if (existing is { State: StudioClientState.Ready, MindbodyClientId: not null })
            return existing.MindbodyClientId;

        var newId = NewIdFor(shopperKey);
        var request = await BuildRequestAsync(shopperKey, newId, homeLocationId, profile, ct);

        var claim = new StudioClient
        {
            ShopperKey = shopperKey,
            HomeLocationId = request.HomeLocation!.Id!.Value,
            State = StudioClientState.Creating,
            CreatedUtc = _time.GetUtcNow().UtcDateTime,
        };

        // Claim first: the primary key refuses a second concurrent creation for this shopper.
        var (inserted, error) = await ClaimAsync(claim, ct);
        if (!inserted)
        {
            var other = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == shopperKey, ct)
                ?? throw error!;
            return await SettleDuplicateAsync(other, request, newId, ct);
        }

        return await CreateAsync(request, newId, shopperKey, ct);
    }

    private async Task<string> SettleDuplicateAsync(StudioClient other, AddClientRequest request, string newId, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow().AddSeconds(10);
        while (true)
        {
            if (other is { State: StudioClientState.Ready, MindbodyClientId: not null })
                return other.MindbodyClientId;

            var age = _time.GetUtcNow().UtcDateTime - other.CreatedUtc;
            if (age > StaleClaim)
            {
                // Nobody can still be running that creation: ask Mindbody whether it happened.
                var found = await FindByNewIdAsync(newId, ct);
                if (found != null)
                    return await MarkReadyAsync(other.ShopperKey, found, ct);
                return await CreateAsync(request, newId, other.ShopperKey, ct);
            }

            if (_time.GetUtcNow() >= deadline)
                throw StudioException.Conflict("client_in_progress", "Your studio profile is still being created. Try again in a moment.");

            await Task.Delay(500, ct);
            other = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == other.ShopperKey, ct)
                ?? throw StudioException.Conflict("client_in_progress", "Your studio profile is still being created. Try again.");
        }
    }

    private async Task<string> CreateAsync(AddClientRequest request, string newId, string shopperKey, CancellationToken ct)
    {
        // The reference is ours alone: a client already holding it was created for this shopper earlier
        // (for instance before our own record was lost), so it is reused, never created twice.
        var already = await FindByNewIdAsync(newId, ct);
        if (already != null)
            return await MarkReadyAsync(shopperKey, already, ct);

        AddClientResponse response;
        try
        {
            response = await _gateway.CallAsync((token, c) => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = request,
            }, cancellationToken: c), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed: look it up by the reference we sent before answering.
            string? found;
            try { found = await FindByNewIdAsync(newId, ct); }
            catch (StudioException)
            {
                _logger.LogError("AddClient outcome unknown and could not be re-read; claim kept for the next attempt");
                throw;
            }
            if (found != null)
                return await MarkReadyAsync(shopperKey, found, ct);
            await ReleaseAsync(shopperKey);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(shopperKey);
            throw;
        }

        var id = response.Client?.Id;
        if (string.IsNullOrWhiteSpace(id))
        {
            var found = await FindByNewIdAsync(newId, ct);
            if (found == null)
            {
                await ReleaseAsync(shopperKey);
                throw new StudioException(424, "studio_unreadable", "The studio did not confirm the new profile.");
            }
            id = found;
        }
        else if (response.Errors is { Count: > 0 })
        {
            // PartialSuccess: the client exists, only non-critical steps failed. Never create it again.
            _logger.LogWarning("AddClient partially succeeded ({Count} non-critical errors)", response.Errors.Count);
        }
        return await MarkReadyAsync(shopperKey, id!, ct);
    }

    private async Task<string> MarkReadyAsync(string shopperKey, string mindbodyId, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.ShopperKey == shopperKey, ct);
        if (row == null) return mindbodyId;
        row.State = StudioClientState.Ready;
        row.MindbodyClientId = mindbodyId;
        await _db.SaveChangesAsync(ct);
        return mindbodyId;
    }

    private async Task ReleaseAsync(string shopperKey)
    {
        // Not tied to the request token: the claim must be released even when the caller has gone.
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.ShopperKey == shopperKey && c.State == StudioClientState.Creating);
        if (row == null) return;
        _db.StudioClients.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
    }

    private async Task<(bool Inserted, Exception? Error)> ClaimAsync(StudioClient claim, CancellationToken ct)
    {
        _db.StudioClients.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (true, null);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return (false, ex);
        }
    }

    private async Task<string?> FindByNewIdAsync(string newId, CancellationToken ct)
    {
        var response = await _gateway.CallAsync((token, c) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClientIDs = new[] { newId },
            RequestIncludeInactive = true,
        }, cancellationToken: c), ct);
        return response.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>"ESHOP" plus 15 hex characters of the shopper key's hash: alphanumeric, unique per shopper, stable across retries.</summary>
    public static string NewIdFor(string shopperKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(shopperKey));
        return "ESHOP" + Convert.ToHexString(hash)[..15];
    }

    private async Task<AddClientRequest> BuildRequestAsync(string shopperKey, string newId, int? homeLocationId, StudioProfile? profile, CancellationToken ct)
    {
        var email = !string.IsNullOrWhiteSpace(profile?.Email) ? profile!.Email!.Trim()
            : shopperKey.Contains('@') ? shopperKey : null;

        var missing = new List<string>();
        if (homeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(profile?.FirstName)) missing.Add("profile.firstName");
        if (string.IsNullOrWhiteSpace(profile?.LastName)) missing.Add("profile.lastName");
        if (email == null) missing.Add("profile.email");
        if (string.IsNullOrWhiteSpace(profile?.StreetAddress)) missing.Add("profile.streetAddress");
        if (string.IsNullOrWhiteSpace(profile?.City)) missing.Add("profile.city");
        if (string.IsNullOrWhiteSpace(profile?.State)) missing.Add("profile.state");
        if (string.IsNullOrWhiteSpace(profile?.PostalCode)) missing.Add("profile.postalCode");
        if (profile?.DateOfBirth is null) missing.Add("profile.dateOfBirth");
        if (string.IsNullOrWhiteSpace(profile?.MobilePhone)) missing.Add("profile.mobilePhone");
        if (string.IsNullOrWhiteSpace(profile?.ReferralSource)) missing.Add("profile.referralSource");
        if (missing.Count > 0)
            throw StudioException.BadRequest("missing_profile",
                "Your first booking needs these details to create your studio profile: " + string.Join(", ", missing) + ".");

        if (profile!.DateOfBirth!.Value > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw StudioException.BadRequest("invalid_date_of_birth", "The date of birth is in the future.");

        // The home location must be one of the studio's locations.
        var (locations, locCut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Locations,
            r => r.PaginationResponse,
            ct);
        var location = locations.FirstOrDefault(l => l.Id == homeLocationId);
        if (location == null)
        {
            if (locCut) throw new StudioException(424, "studio_unavailable", "The studio locations could not be checked right now.");
            throw StudioException.NotFound("location_not_found", $"Location {homeLocationId} is not one of the studio's locations.");
        }

        // The referral source must be one of the studio's referral types.
        var referral = await _gateway.CallAsync((token, c) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = token }, cancellationToken: c), ct);
        var referralType = referral.ReferralTypes?.FirstOrDefault(r =>
            string.Equals(r, profile.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referralType == null)
            throw StudioException.BadRequest("invalid_referral_source",
                "The referral source must be one of: " + string.Join(", ", referral.ReferralTypes ?? Array.Empty<string>()) + ".");

        // Every field the site requires of a new client must be given.
        var required = await _gateway.CallAsync((token, c) => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gateway.SiteId, Authorization = token }, cancellationToken: c), ct);
        var unsupported = (required.RequiredClientFields ?? Array.Empty<string>())
            .Where(f => !SuppliedFields.Contains(f))
            .ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("unsupported_required_field",
                "The studio requires details this app does not collect: " + string.Join(", ", unsupported) + ".");

        return new AddClientRequest
        {
            FirstName = profile.FirstName!.Trim(),
            LastName = profile.LastName!.Trim(),
            NewId = newId,
            Email = email,
            AddressLine1 = profile.StreetAddress!.Trim(),
            City = profile.City!.Trim(),
            State = profile.State!.Trim(),
            PostalCode = profile.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(profile.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = profile.MobilePhone!.Trim(),
            ReferredBy = referralType,
            HomeLocation = new Location { Id = location.Id },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
    }

    // Names Mindbody may list as required that this app collects (case-insensitive).
    private static readonly HashSet<string> SuppliedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode",
        "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
    };
}
