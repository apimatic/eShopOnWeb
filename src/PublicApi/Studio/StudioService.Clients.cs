using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using ClientReq = MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    // Required-field names Mindbody may report that the first-booking details cover (compared ignoring case/spaces).
    private static readonly HashSet<string> CollectedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "Address", "City", "State", "PostalCode",
        "MobilePhone", "ReferredBy", "HomeLocation", "HomeLocationId",
    };

    public Task<StudioClientLink?> GetLink(string userKey) =>
        Db(db => db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserKey == userKey));

    /// <summary>
    /// The shopper's Mindbody client, created once from their eShop identity. One claim row per user (primary key);
    /// a request that finds the claim waits for it to complete and shares the result.
    /// </summary>
    private async Task<StudioClientLink> EnsureClient(string userKey, string email, StudioClientDetails? details, StudioBudget b)
    {
        while (true)
        {
            b.Work.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            var link = await GetLink(userKey);
            if (link is null)
            {
                if (details is null)
                    throw StudioException.BadRequest("This is your first booking: the client details are required.", "client_details_required");
                await ValidateDetails(details, email, b.Work);
                var fresh = new StudioClientLink
                {
                    UserKey = userKey, State = "Pending", HomeLocationId = details.HomeLocationId!.Value, UpdatedUtc = now.UtcDateTime,
                };
                if (!await TryInsert(fresh)) continue;
                return await CreateAtStudio(userKey, email, details, reconcileFirst: false, b);
            }
            if (link.State == "Done") return link;
            if (IsStale(link.UpdatedUtc, link.Unknown, now))
            {
                var taken = await Db(async db =>
                {
                    var r = await db.StudioClientLinks.FindAsync(userKey);
                    if (r is null || r.Version != link.Version) return false;
                    r.Version++; r.UpdatedUtc = now.UtcDateTime; r.Unknown = false;
                    try { await db.SaveChangesAsync(); return true; }
                    catch (DbUpdateConcurrencyException) { return false; }
                });
                if (!taken) continue;
                if (details is not null) await ValidateDetails(details, email, b.Work);
                return await CreateAtStudio(userKey, email, details, reconcileFirst: true, b);
            }
            await Task.Delay(ClaimPoll, b.Work);
        }
    }

    private async Task<StudioClientLink> CreateAtStudio(string userKey, string email, StudioClientDetails? d, bool reconcileFirst, StudioBudget b)
    {
        try
        {
            if (reconcileFirst)
            {
                var existing = await FindClientByEmail(email, b.Settle);
                if (existing?.Id is not null) return await CompleteLink(userKey, existing, d?.HomeLocationId);
            }
            if (d is null)
            {
                await ReleaseLink(userKey);
                throw StudioException.BadRequest("This is your first booking: the client details are required.", "client_details_required");
            }
            var response = await _gateway.Call(a => _gateway.Client.ClientApi.AddClient(new ClientReq.AddClientOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                Body = new AddClientRequest
                {
                    FirstName = d.FirstName!.Trim(),
                    LastName = d.LastName!.Trim(),
                    Email = email.Trim(),
                    AddressLine1 = d.StreetAddress!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobileNumber!.Trim(),
                    ReferredBy = d.HowHeard,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                    // no consent has been captured for these
                    SendScheduleEmails = false,
                    SendAccountEmails = false,
                    SendPromotionalEmails = false,
                },
            }, cancellationToken: b.Work), b.Work, write: true);
            var created = response.Client;
            if (created?.Id is null)
            {
                await ReleaseLink(userKey);
                throw StudioException.Refused("The studio did not create the client.", "client_not_created");
            }
            return await CompleteLink(userKey, created, d.HomeLocationId);
        }
        catch (StudioUnknownOutcomeException)
        {
            // the create may have landed: settle it by looking the client up by the email we sent
            Client? found; var known = true;
            try { found = await FindClientByEmail(email, b.Settle); }
            catch (Exception ex) when (ex is StudioException or OperationCanceledException) { found = null; known = false; }
            if (found?.Id is not null) return await CompleteLink(userKey, found, d?.HomeLocationId);
            if (known)
            {
                await ReleaseLink(userKey);
                throw StudioException.Unavailable("Your studio profile could not be created. Please try again.", "client_not_created");
            }
            await MarkLinkUnknown(userKey);
            _logger.LogError("Studio client creation outcome unknown for a user; the next request re-reads before writing.");
            throw StudioException.Unavailable("Your studio profile could not be confirmed yet. Please try again shortly.", "outcome_unknown");
        }
        catch (StudioException ex) when (ex.Status != 400 || ex.Code != "client_details_required")
        {
            // the studio may already hold this client (an earlier attempt, another instance, a refusal because it exists)
            Client? found = null;
            try { found = await FindClientByEmail(email, b.Settle); }
            catch (Exception inner) when (inner is StudioException or OperationCanceledException) { }
            if (found?.Id is not null) return await CompleteLink(userKey, found, d?.HomeLocationId);
            await ReleaseLink(userKey);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkLinkUnknown(userKey);
            throw;
        }
    }

    private async Task<Client?> FindClientByEmail(string email, CancellationToken ct)
    {
        var (clients, truncated) = await StudioGateway.Walk<ClientWithSuspensionInfo>(async offset =>
        {
            var r = await _gateway.Call(a => _gateway.Client.ClientApi.GetClients(new ClientReq.GetClientsOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                RequestSearchText = email.Trim(),
                RequestIncludeInactive = true,
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        });
        var hit = clients.FirstOrDefault(c => string.Equals(c.Email?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase));
        if (hit is null && truncated) throw StudioException.Unavailable("The studio client list could not be read completely.", "studio_incomplete");
        return hit is null ? null : new Client { Id = hit.Id, UniqueId = hit.UniqueId, Email = hit.Email };
    }

    private Task<StudioClientLink> CompleteLink(string userKey, Client client, int? homeLocation) => Db(async db =>
    {
        var r = await db.StudioClientLinks.FindAsync(userKey);
        if (r is null) { r = new StudioClientLink { UserKey = userKey }; db.StudioClientLinks.Add(r); }
        r.State = "Done"; r.MindbodyClientId = client.Id; r.MindbodyUniqueId = client.UniqueId; r.Unknown = false;
        if (homeLocation is not null) r.HomeLocationId = homeLocation.Value;
        r.Version++; r.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return r;
    });

    private Task ReleaseLink(string userKey) => Db(async db =>
    {
        var r = await db.StudioClientLinks.FindAsync(userKey);
        if (r is not null && r.State != "Done") { db.StudioClientLinks.Remove(r); await db.SaveChangesAsync(); }
        return 0;
    });

    private Task MarkLinkUnknown(string userKey) => Db(async db =>
    {
        var r = await db.StudioClientLinks.FindAsync(userKey);
        if (r is not null && r.State != "Done") { r.Unknown = true; r.Version++; await db.SaveChangesAsync(); }
        return 0;
    });

    private async Task ValidateDetails(StudioClientDetails d, string email, CancellationToken ct)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(d.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(d.LastName)) missing.Add("lastName");
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobileNumber)) missing.Add("mobileNumber");
        if (string.IsNullOrWhiteSpace(d.HowHeard)) missing.Add("howHeard");
        if (missing.Count > 0)
            throw StudioException.BadRequest("Missing client details: " + string.Join(", ", missing) + ".", "client_details_required");
        if (!email.Contains('@'))
            throw StudioException.BadRequest("Your user name is not an email address, which the studio needs.", "email_required");
        if (d.DateOfBirth!.Value >= DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw StudioException.BadRequest("dateOfBirth must be in the past.");

        var locations = await _gateway.GetLocations(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest("homeLocationId is not one of the studio's locations.", "unknown_location");
        var referrals = await _gateway.GetReferralTypes(ct);
        var match = referrals.FirstOrDefault(r => string.Equals(r, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw StudioException.BadRequest("howHeard must be one of: " + string.Join(", ", referrals) + ".", "unknown_referral");
        d.HowHeard = match;

        var required = await _gateway.GetRequiredClientFields(ct);
        var unsupported = required.Where(r => !CollectedFields.Contains(r.Replace(" ", ""))).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Refused("The studio requires client details this app cannot collect: " + string.Join(", ", unsupported) + ".", "unsupported_required_field");
    }
}
