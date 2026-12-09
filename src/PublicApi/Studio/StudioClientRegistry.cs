using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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

/// <summary>
/// A shopper is a studio client, created once from their eShop identity at the home location they choose
/// when they first book. The link is kept in <see cref="StudioClient"/>.
/// </summary>
public class StudioClientRegistry
{
    private readonly MindbodyGateway _gw;
    private readonly StudioSiteContext _site;
    private readonly ClaimStore _claims;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientRegistry> _logger;

    public StudioClientRegistry(MindbodyGateway gw, StudioSiteContext site, ClaimStore claims, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioClientRegistry> logger)
    {
        _gw = gw;
        _site = site;
        _claims = claims;
        _db = db;
        _users = users;
        _logger = logger;
    }

    public Task<StudioClient?> FindAsync(string userName, CancellationToken ct) =>
        _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);

    /// <summary>The Mindbody client id for the shopper; creates the client on the shopper's first booking.</summary>
    public async Task<string> EnsureClientAsync(string userName, FirstBookingDetails? details, CancellationToken ct)
    {
        var existing = await FindAsync(userName, ct);
        if (existing != null) return existing.MindbodyClientId;

        // Validate everything the studio asks of a new client before any Mindbody write.
        var d = details ?? new FirstBookingDetails();
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "A first booking must include the details the studio asks of every new client; missing: "
                + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(d.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob > DateOnly.FromDateTime(DateTime.UtcNow) || dob.Year < 1900)
            throw new StudioException(400, "dateOfBirth must be a past date written yyyy-MM-dd.");

        var location = await _site.RequireLocationAsync(d.HomeLocationId!.Value, ct);
        var referral = await _site.RequireReferralTypeAsync(d.ReferredBy!, ct);

        var user = await _users.FindByNameAsync(userName)
            ?? throw new StudioException(401, "The signed-in user is not known.");
        var email = user.Email ?? userName;

        var result = await _claims.RunAsync("client:" + userName, async () =>
        {
            var again = await FindAsync(userName, ct);
            if (again != null) return Done(again.MindbodyClientId);

            // An existing studio client with this e-mail (an earlier attempt, another instance, a client the
            // studio already had) is adopted rather than created twice.
            var found = await FindByEmailAsync(email, ct);
            if (found == null)
            {
                var (first, last) = Names(d, email);
                try
                {
                    var res = await _gw.CallAsync(t => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = t,
                        Body = new AddClientRequest
                        {
                            FirstName = first,
                            LastName = last,
                            Email = email,
                            AddressLine1 = d.AddressLine1!.Trim(),
                            City = d.City!.Trim(),
                            State = d.State!.Trim(),
                            PostalCode = d.PostalCode!.Trim(),
                            BirthDate = StudioSiteContext.PlainDate(dob),
                            MobilePhone = d.MobilePhone!.Trim(),
                            ReferredBy = referral,
                            HomeLocation = new Location { Id = location.Id },
                        },
                    }, MindbodyGateway.WriteOptions, ct), true, ct);
                    if (res.Errors is { Count: > 0 })
                        _logger.LogWarning("Mindbody created the client but reported {Count} follow-up error(s); the client is kept", res.Errors.Count);
                    if (res.Client?.Id is not { Length: > 0 } id)
                        throw new StudioException(503, "The studio system did not return the new client.");
                    found = (id, res.Client.UniqueId);
                }
                catch (StudioException ex) when (ex.StatusCode != 400 || ex is StudioUnknownOutcomeException)
                {
                    // Unknown outcome (or a duplicate-style refusal): settle it by looking the client up.
                    found = await FindByEmailAsync(email, ct) ?? throw ex;
                }
                catch (StudioException ex) when (ex.StatusCode == 400)
                {
                    // The provider may refuse because the record exists already; if it does, carry on with it.
                    found = await FindByEmailAsync(email, ct) ?? throw ex;
                }
            }

            await SaveMappingAsync(userName, found.Value.Id, found.Value.UniqueId, ct);
            return Done(found.Value.Id);
        }, ct);

        using var doc = JsonDocument.Parse(result.Json);
        return doc.RootElement.GetProperty("clientId").GetString()!;
    }

    private static StudioResult Done(string clientId) => new(200, StudioJson.Serialize(new { clientId }));

    private static (string First, string Last) Names(FirstBookingDetails d, string email)
    {
        // The eShop identity holds no names: use what the shopper gave, else the e-mail's local part.
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? email.Split('@')[0] : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim();
        return (first, last);
    }

    private async Task<(string Id, long? UniqueId)?> FindByEmailAsync(string email, CancellationToken ct)
    {
        var (clients, _) = await Paging.AllAsync<ClientWithSuspensionInfo>(async (off, lim) =>
        {
            var r = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = lim,
                RequestOffset = off,
            }, cancellationToken: ct), false, ct);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, ct);
        var match = clients.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Id));
        return match == null ? null : (match.Id!, match.UniqueId);
    }

    private async Task SaveMappingAsync(string userName, string clientId, long? uniqueId, CancellationToken ct)
    {
        _db.StudioClients.Add(new StudioClient
        {
            UserName = userName,
            MindbodyClientId = clientId,
            MindbodyUniqueId = uniqueId,
            CreatedUtc = DateTime.UtcNow,
        });
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // Another instance recorded the same link first; theirs stands.
            _db.ChangeTracker.Clear();
            if (await FindAsync(userName, ct) == null) throw;
        }
    }
}
