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
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Makes sure a signed-in shopper is a studio client: created once from the eShop identity, at the home
/// location chosen on the first booking. The <see cref="StudioClient"/> row is the claim that refuses a second
/// creation; it is written before Mindbody is called.
/// </summary>
public class StudioClientService
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly StudioCatalogService _catalog;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        StudioCatalogService catalog, ILogger<StudioClientService> logger)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _catalog = catalog;
        _logger = logger;
    }

    public static string KeyOf(string userName) => userName.Trim().ToUpperInvariant();

    /// <summary>The Mindbody client id for an existing studio client, or null when the user is not one yet.</summary>
    public async Task<string?> FindActiveAsync(string userName, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserKey == KeyOf(userName), ct);
        return row is { State: StudioClient.ActiveState } ? row.MindbodyClientId : null;
    }

    public async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var key = KeyOf(userName);
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key, ct);
        if (row is { State: StudioClient.ActiveState })
            return row.MindbodyClientId!;

        if (details is null || details.IsEmpty)
        {
            throw StudioException.Unprocessable(
                "This is your first booking, so the studio needs your details: " + string.Join(", ", new StudioClientDetails().Missing()) + ".");
        }

        var user = await _users.FindByNameAsync(userName)
            ?? throw StudioException.NotFound("The signed-in user does not exist.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw StudioException.Unprocessable("Your account has no email address, which the studio needs.");

        var body = await BuildClientAsync(user.Email!, userName, details, ct);

        var claimedByUs = false;
        if (row is null)
        {
            row = new StudioClient { UserKey = key, State = StudioClient.PendingState, HomeLocationId = body.HomeLocation!.Id!.Value };
            _db.StudioClients.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                claimedByUs = true;
            }
            catch (DbUpdateException)
            {
                // Another request claimed this shopper first.
                _db.ChangeTracker.Clear();
                row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key, ct)
                    ?? throw StudioException.Conflict("Your studio account is being set up, try again shortly.");
                if (row.State == StudioClient.ActiveState)
                    return row.MindbodyClientId!;
            }
            catch (OperationCanceledException)
            {
                _db.ChangeTracker.Clear();
                throw;
            }
        }

        // A claim that is Pending may be ours from an earlier try that did not finish, or another request's
        // that is still running. Ask the studio before sending a second AddClient.
        var existing = await FindDuplicateAsync(body, ct);
        if (existing is not null)
            return await ActivateAsync(row, existing, ct);

        if (!claimedByUs && DateTime.UtcNow - row.CreatedUtc < Lease)
            throw StudioException.Conflict("Your studio account is being set up, try again shortly.");

        if (!claimedByUs)
        {
            row.CreatedUtc = DateTime.UtcNow;
            row.ConcurrencyToken = Guid.NewGuid();
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                throw StudioException.Conflict("Your studio account is being set up, try again shortly.");
            }
        }

        try
        {
            var response = await _gateway.WriteAsync((token, opts, c) => _gateway.Client.ClientApi.AddClient(
                new AddClientOperationRequest { SiteId = _gateway.SiteId, Authorization = token, Body = body }, opts, c), ct);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                var detail = response.Errors?.FirstOrDefault()?.ToString();
                _logger.LogWarning("AddClient answered without a client: {Status} {Detail}", response.Status, detail);
                existing = await FindDuplicateAsync(body, ct);
                if (existing is null)
                {
                    await ReleaseAsync(row, ct);
                    throw StudioException.Unprocessable("The studio could not create your client record.");
                }

                return await ActivateAsync(row, existing, ct);
            }

            return await ActivateAsync(row, id!, ct);
        }
        catch (StudioException ex) when (ex.IsTransportFailure)
        {
            // The client may or may not exist. Look for it before answering.
            var found = await TryFindAfterFailureAsync(body, ct);
            if (found is not null)
                return await ActivateAsync(row, found, ct);
            row.CreatedUtc = DateTime.UtcNow - Lease - Lease; // unknown outcome: the next request settles it
            row.ConcurrencyToken = Guid.NewGuid();
            await SaveQuietlyAsync(ct);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            var found = await TryFindAfterFailureAsync(body, ct);
            if (found is not null)
                return await ActivateAsync(row, found, ct);
            await ReleaseAsync(row, ct);
            throw;
        }
    }

    private async Task<string?> TryFindAfterFailureAsync(AddClientRequest body, CancellationToken ct)
    {
        try
        {
            return await FindDuplicateAsync(body, ct);
        }
        catch (StudioException)
        {
            return null;
        }
    }

    private async Task<string?> FindDuplicateAsync(AddClientRequest body, CancellationToken ct)
    {
        var found = await _catalog.PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.ClientApi.GetClientDuplicates(
                new GetClientDuplicatesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestFirstName = body.FirstName,
                    RequestLastName = body.LastName,
                    RequestEmail = body.Email,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.ClientDuplicates,
            r => r.PaginationResponse?.TotalResults);

        return found.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(d.Id)
            && string.Equals(d.Email, body.Email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.FirstName, body.FirstName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.LastName, body.LastName, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> ActivateAsync(StudioClient row, string mindbodyId, CancellationToken ct)
    {
        row.State = StudioClient.ActiveState;
        row.MindbodyClientId = mindbodyId;
        row.ConcurrencyToken = Guid.NewGuid();
        await _db.SaveChangesAsync(ct);
        return mindbodyId;
    }

    private async Task ReleaseAsync(StudioClient row, CancellationToken ct)
    {
        _db.StudioClients.Remove(row);
        await SaveQuietlyAsync(ct);
    }

    private async Task SaveQuietlyAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not update the studio client claim.");
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<AddClientRequest> BuildClientAsync(string email, string userName, StudioClientDetails d, CancellationToken ct)
    {
        var missing = d.Missing();
        if (missing.Count > 0)
            throw StudioException.Unprocessable("Missing client details: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow) || d.DateOfBirth.Value.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date of birth.");

        var locations = await _catalog.PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest { SiteId = _gateway.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, opts, c), ct),
            r => r.Locations,
            r => r.PaginationResponse?.TotalResults);
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location is null)
            throw StudioException.Unprocessable($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referral = await _gateway.ReadAsync((token, opts, c) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = token }, opts, c), ct);
        var referralName = referral.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referralName is null)
            throw StudioException.Unprocessable("referredBy must be one of: " + string.Join(", ", referral.ReferralTypes ?? new List<string>()) + ".");

        var required = await _gateway.ReadAsync((token, opts, c) => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gateway.SiteId, Authorization = token }, opts, c), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "Email", "FirstName", "LastName",
        };
        var unsupported = (required.RequiredClientFields ?? new List<string>()).Where(f => !supplied.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("The studio also requires: " + string.Join(", ", unsupported) + ".");

        var local = email.Split('@')[0];
        return new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName!.Trim(),
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "eShopOnWeb" : d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(d.DateOfBirth.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referralName,
            HomeLocation = new Location { Id = location.Id },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
    }
}
