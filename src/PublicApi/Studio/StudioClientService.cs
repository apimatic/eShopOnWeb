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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Maps an eShop identity to its studio client. The client is created once: the StudioClient row is claimed
/// (primary key = the identity) before Mindbody is asked to create anything, so a repeated or concurrent first
/// booking cannot create two clients.
/// </summary>
public class StudioClientService
{
    public static readonly TimeSpan PendingWindow = TimeSpan.FromMinutes(2);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioSite _site;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, MindbodyGateway gateway, StudioSite site,
        UserManager<ApplicationUser> users, ILogger<StudioClientService> logger)
    {
        _db = db;
        _gw = gateway;
        _site = site;
        _users = users;
        _logger = logger;
    }

    public static string UserKey(string userName) => userName.Trim().ToUpperInvariant();

    /// <summary>The Mindbody client id of a shopper who already has a studio client; null otherwise.</summary>
    public async Task<string?> FindAsync(string userName, CancellationToken ct)
    {
        var key = UserKey(userName);
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserKey == key, ct);
        return row is { Status: StudioClaimStatus.Active } ? row.MindbodyClientId : null;
    }

    /// <summary>
    /// The Mindbody client id for an eShop user, creating the studio client on the first booking.
    /// <paramref name="details"/> is required only when the client does not exist yet.
    /// </summary>
    public async Task<string> ResolveAsync(string userName, NewClientDetails? details, CancellationToken ct)
    {
        var key = UserKey(userName);
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserKey == key, ct);
        if (existing is { Status: StudioClaimStatus.Active, MindbodyClientId: not null })
            return existing.MindbodyClientId;

        // First booking: the new-client details are needed (checked before anything is claimed or sent).
        var email = await EmailOfAsync(userName);
        var prepared = await PrepareAsync(details, email, ct);

        StudioClient claim;
        if (existing is null)
        {
            claim = new StudioClient { UserKey = key, Status = StudioClaimStatus.Pending, CreatedUtc = _site.UtcNow };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);   // the claim: a second insert of the same key is refused by the store
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                var winner = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserKey == key, ct);
                if (winner is { Status: StudioClaimStatus.Active, MindbodyClientId: not null })
                    return winner.MindbodyClientId;
                throw StudioException.Conflict("Your studio profile is being created; try again in a moment.");
            }
        }
        else
        {
            // A pending claim left by an earlier attempt: take it over only once it is stale.
            if (_site.UtcNow - existing.CreatedUtc < PendingWindow)
                throw StudioException.Conflict("Your studio profile is being created; try again in a moment.");
            claim = await _db.StudioClients.FirstAsync(c => c.UserKey == key, ct);
            claim.CreatedUtc = _site.UtcNow;
            await _db.SaveChangesAsync(ct);
            var adopted = await FindExistingAsync(prepared, ct);
            if (adopted is not null)
                return await CompleteAsync(claim, adopted, ct);
        }

        string? clientId = null;
        try
        {
            var response = await _gw.WriteAsync((token, options, c) => _gw.Client.ClientApi.AddClient(
                new AddClientOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = prepared.Body,
                }, options, c), ct);
            clientId = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(clientId))
                throw new MindbodyUnknownOutcomeException("The studio created a client without returning its id.",
                    new InvalidOperationException("No client id"));
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            // The connection failed after Mindbody may have created the client: find it by what we sent.
            _logger.LogWarning(ex, "Settling an unknown AddClient outcome for a studio client.");
            clientId = await FindExistingAsync(prepared, ct);
            if (clientId is null)
                throw StudioException.Unavailable("The studio could not confirm your profile; try again in a few minutes.", ex);
        }
        catch (StudioException ex) when (ex.StatusCode is 409 or 422)
        {
            // Mindbody refuses a second client with the same name and email: that is this person's own earlier client.
            clientId = await FindExistingAsync(prepared, ct);
            if (clientId is null)
            {
                await ReleaseAsync(key, ct);
                throw;
            }
        }
        catch (StudioException)
        {
            await ReleaseAsync(key, ct);
            throw;
        }

        return await CompleteAsync(claim, clientId, ct);
    }

    private async Task<string> CompleteAsync(StudioClient claim, string clientId, CancellationToken ct)
    {
        claim.MindbodyClientId = clientId;
        claim.Status = StudioClaimStatus.Active;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Studio client {ClientId} is now linked to an eShop identity.", clientId);
        return clientId;
    }

    private async Task ReleaseAsync(string key, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key, ct);
        if (row is { Status: StudioClaimStatus.Pending })
        {
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task<string?> EmailOfAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@'))
            email = userName;
        if (string.IsNullOrWhiteSpace(email))
            throw StudioException.Unprocessable("Your account has no email address, which the studio needs.");
        return email;
    }

    // ---- validation of the first-booking details -----------------------------------------------------------------

    private sealed record Prepared(AddClientRequest Body, string Email, string FirstName, string LastName);

    private static readonly HashSet<string> SupportedRequiredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
        "ReferredBy", "HomeLocation",
    };

    private async Task<Prepared> PrepareAsync(NewClientDetails? d, string? email, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(bool ok, string name) { if (!ok) missing.Add(name); }
        Need(d?.HomeLocationId is > 0, "homeLocationId");
        Need(!string.IsNullOrWhiteSpace(d?.FirstName), "firstName");
        Need(!string.IsNullOrWhiteSpace(d?.LastName), "lastName");
        Need(!string.IsNullOrWhiteSpace(d?.StreetAddress), "streetAddress");
        Need(!string.IsNullOrWhiteSpace(d?.City), "city");
        Need(!string.IsNullOrWhiteSpace(d?.State), "state");
        Need(!string.IsNullOrWhiteSpace(d?.PostalCode), "postalCode");
        Need(d?.DateOfBirth is not null, "dateOfBirth");
        Need(!string.IsNullOrWhiteSpace(d?.MobileNumber), "mobileNumber");
        Need(!string.IsNullOrWhiteSpace(d?.HowHeardOfStudio), "howHeardOfStudio");
        if (missing.Count > 0)
            throw StudioException.BadRequest(
                "This is your first booking, so the studio needs these details too: " + string.Join(", ", missing) + ".");

        var dob = d!.DateOfBirth!.Value;
        if (dob > DateOnly.FromDateTime(_site.UtcNow.UtcDateTime) || dob.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth must be a real date in the past.");

        var digits = new string(d.MobileNumber!.Where(char.IsDigit).ToArray());
        if (digits.Length is < 7 or > 15 || d.MobileNumber!.Any(ch => !(char.IsDigit(ch) || " +-().".Contains(ch))))
            throw StudioException.BadRequest("mobileNumber is not a valid phone number.");

        var locations = await _site.GetLocationsAsync(ct);
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location is null)
            throw StudioException.BadRequest("homeLocationId is not one of the studio's locations.");

        var referrals = await _site.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.HowHeardOfStudio!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("howHeardOfStudio must be one of: " + string.Join(", ", referrals) + ".");

        var required = await _site.GetRequiredClientFieldsAsync(ct);
        var unsupported = required.Where(f => !SupportedRequiredFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable(
                "The studio requires client details the app cannot collect yet: " + string.Join(", ", unsupported) + ".");

        var body = new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = StudioSite.DateParam(dob, await _site.GetZoneAsync(ct)),
            MobilePhone = d.MobileNumber!.Trim(),
            ReferredBy = referral,
            HomeLocation = new MindbodyPublicApi.Models.Location { Id = location.Id },
            SendScheduleEmails = false,
            SendAccountEmails = false,
            SendPromotionalEmails = false,
        };
        return new Prepared(body, email!, body.FirstName, body.LastName);
    }

    /// <summary>Looks a client up by the email and name sent to AddClient; used to settle an unknown outcome.</summary>
    private async Task<string?> FindExistingAsync(Prepared p, CancellationToken ct)
    {
        var (items, truncated) = await _gw.ReadAllPagesAsync<ClientDuplicate>(async (token, options, offset, limit, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestEmail = p.Email,
                RequestFirstName = p.FirstName,
                RequestLastName = p.LastName,
                RequestLimit = limit,
                RequestOffset = offset,
            }, options, c);
            return (r.ClientDuplicates, r.PaginationResponse);
        }, 5, ct);

        var match = items.FirstOrDefault(i =>
            string.Equals(i.Email, p.Email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(i.FirstName?.Trim(), p.FirstName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(i.LastName?.Trim(), p.LastName, StringComparison.OrdinalIgnoreCase));
        if (match is null && truncated)
            throw StudioException.Unavailable("The studio could not confirm your profile; try again in a few minutes.");
        return match?.Id;
    }
}
