using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Maps an eShop identity to its Mindbody client: created once, at the home location the shopper chooses with
/// their first booking. The <see cref="StudioClient"/> row is the claim (its primary key is the eShop user
/// name); a second request for the same shopper is refused by the store and reads the first one's result.
/// </summary>
public sealed class StudioClientService
{
    private static readonly HashSet<string> SupportedRequiredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "BirthDate", "Birthday", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "HomeLocation", "ReferredBy",
    };

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioCatalogService _catalog;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, MindbodyGateway gw, StudioCatalogService catalog, SiteClock clock, ILogger<StudioClientService> logger)
    {
        _db = db;
        _gw = gw;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The studio client id of an already registered shopper, or null.</summary>
    public async Task<string?> FindRegisteredAsync(string buyer, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerId == buyer, ct);
        return row is { State: StudioClientState.Ready } ? row.MindbodyClientId : null;
    }

    public static string EmailOf(string buyer)
    {
        if (!MailAddress.TryCreate(buyer, out var addr) || addr.Address != buyer)
            throw StudioException.BadRequest("The signed-in user name is not an email address, so no studio client can be made for it.");
        return buyer;
    }

    /// <summary>Returns the shopper's studio client id, creating the client (once) when this is their first booking.</summary>
    public async Task<string> EnsureClientAsync(string buyer, StudioRegistration? registration, CancellationToken ct)
    {
        var email = EmailOf(buyer);
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.BuyerId == buyer, ct);
        if (row is { State: StudioClientState.Ready, MindbodyClientId: not null }) return row.MindbodyClientId;

        var ownsClaim = false;
        if (row is null)
        {
            row = new StudioClient { BuyerId = buyer, State = StudioClientState.Creating };
            _db.StudioClients.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                ownsClaim = true;
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                // A concurrent request claimed it first: read what it recorded.
                _db.Entry(row).State = EntityState.Detached;
                row = await _db.StudioClients.FirstOrDefaultAsync(c => c.BuyerId == buyer, ct)
                      ?? throw StudioException.Conflict("The studio client is being created, try again.");
                if (row is { State: StudioClientState.Ready, MindbodyClientId: not null }) return row.MindbodyClientId;
            }
        }

        string id;
        try
        {
            id = await CreateOrFindAsync(email, registration, ct);
        }
        catch (StudioException) when (ownsClaim)
        {
            _db.StudioClients.Remove(row);          // nothing was created: release the claim
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        row.MindbodyClientId = id;
        row.State = StudioClientState.Ready;
        row.HomeLocationId ??= registration?.HomeLocationId;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Studio client linked for a shopper (Mindbody client {ClientId})", id);
        return id;
    }

    /// <summary>The stored client no longer exists in Mindbody: find or create it again and re-link.</summary>
    public async Task<string> RelinkAsync(string buyer, StudioRegistration? registration, CancellationToken ct)
    {
        var email = EmailOf(buyer);
        var id = await CreateOrFindAsync(email, registration, ct);
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.BuyerId == buyer, ct);
        if (row is null)
        {
            row = new StudioClient { BuyerId = buyer };
            _db.StudioClients.Add(row);
        }
        row.MindbodyClientId = id;
        row.State = StudioClientState.Ready;
        await _db.SaveChangesAsync(ct);
        return id;
    }

    private async Task<string> CreateOrFindAsync(string email, StudioRegistration? reg, CancellationToken ct)
    {
        var existing = await FindByEmailAsync(email, ct);
        if (existing is not null) return existing;

        if (reg is null)
            throw StudioException.BadRequest("A first booking needs the shopper's registration details: homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referral.");
        var body = await BuildClientAsync(email, reg, ct);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await _gw.CallAsync(token => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, Body = body,
                }, cancellationToken: ct), ct);
                return response.Client?.Id ?? throw new StudioException(502, "The studio did not return the new client.");
            }
            catch (MindbodyRefusal r) when (r.Code == "InvalidClientCreation")
            {
                // "Client creation cannot result in duplicate client records": the client exists (another
                // request, instance or channel made it). Re-read it and use it.
                var found = await FindByEmailAsync(email, ct);
                if (found is not null) return found;
                throw StudioException.Conflict(r.Reason);
            }
            catch (MindbodyUnknownException) when (attempt == 0)
            {
                // The create may have landed. Look it up by the email we sent before sending it again.
                var found = await FindByEmailAsync(email, ct);
                if (found is not null) return found;
            }
            catch (MindbodyUnknownException ex)
            {
                var found = await FindByEmailAsync(email, ct);
                if (found is not null) return found;
                throw new StudioException(504, "The studio system did not confirm the new client, try again.", ex);
            }
            catch (MindbodyRefusal r)
            {
                throw r.ToStudioException();
            }
        }
    }

    private async Task<string?> FindByEmailAsync(string email, CancellationToken ct)
    {
        var (items, truncated, _) = await StudioCatalogService.PageAsync(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestSearchText = email, RequestIncludeInactive = true,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<MindbodyPublicApi.Models.ClientWithSuspensionInfo>?)r.Clients, r.PaginationResponse);
        }, ct);
        var match = items.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && c.Id is not null);
        if (match is null && truncated) throw new MindbodyUnknownException("The client search could not be completed.");
        return match?.Id;
    }

    private async Task<MindbodyPublicApi.Models.AddClientRequest> BuildClientAsync(string email, StudioRegistration reg, CancellationToken ct)
    {
        var missing = new List<string>();
        if (reg.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(reg.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(reg.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(reg.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(reg.PostalCode)) missing.Add("postalCode");
        if (reg.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(reg.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(reg.Referral)) missing.Add("referral");
        if (missing.Count > 0) throw StudioException.BadRequest("Registration is missing: " + string.Join(", ", missing) + ".");
        if (reg.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow)) throw StudioException.BadRequest("birthDate is in the future.");

        // Cross-checks against what the studio offers: its locations, referral types and required client fields.
        await _catalog.FindLocationAsync(reg.HomeLocationId!.Value, ct);

        var referrals = await _gw.CallAsync(token => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = token, RequestIncludeInactive = false,
        }, cancellationToken: ct), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, reg.Referral!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw StudioException.BadRequest("referral must be one of: " + string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");

        var required = await _gw.CallAsync(token => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _gw.SiteId, Authorization = token,
        }, cancellationToken: ct), ct);
        var unsupported = (required.RequiredClientFields ?? Array.Empty<string>()).Where(f => !SupportedRequiredFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Conflict("The studio requires client details this app does not collect: " + string.Join(", ", unsupported) + ".");

        var at = email.IndexOf('@');
        var local = email[..at];
        var domainLabel = email[(at + 1)..].Split('.')[0];
        return new MindbodyPublicApi.Models.AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(reg.FirstName) ? local : reg.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(reg.LastName) ? domainLabel : reg.LastName.Trim(),
            Email = email,
            AddressLine1 = reg.AddressLine1!.Trim(),
            City = reg.City!.Trim(),
            State = reg.State!.Trim(),
            PostalCode = reg.PostalCode!.Trim(),
            MobilePhone = reg.MobilePhone!.Trim(),
            // a calendar date: sent at midnight UTC so no offset can move it to another day
            BirthDate = new DateTimeOffset(reg.BirthDate.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            HomeLocation = new MindbodyPublicApi.Models.Location { Id = reg.HomeLocationId },
            ReferredBy = referral,
            ReactivateInactiveClient = true,
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
    }
}
