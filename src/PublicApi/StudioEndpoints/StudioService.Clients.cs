using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public partial class StudioService
{
    /// <summary>
    /// The studio client of this shopper. A shopper becomes a client once, from their eShop
    /// identity, at the home location they choose with their first booking.
    /// </summary>
    private async Task<string> EnsureClientAsync(string identityName, string identity, NewClientDetails? details, CancellationToken ct)
    {
        var link = await _claims.FindLinkAsync(identity, ct);
        if (link is { State: StudioClientLink.Done })
            return link.MindbodyClientId;

        if (link is { State: StudioClientLink.Pending })
            return await AwaitOrSettleLinkAsync(identity, link, ct) ?? await CreateClientAsync(identityName, identity, details, ct);

        return await CreateClientAsync(identityName, identity, details, ct);
    }

    private async Task<string?> AwaitOrSettleLinkAsync(string identity, StudioClientLink link, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - link.UpdatedUtc <= StudioClaimStore.StaleAfter)
        {
            var finished = await _claims.WaitForLinkAsync(identity, ct);
            if (finished is { State: StudioClientLink.Done })
                return finished.MindbodyClientId;
            if (finished is { State: StudioClientLink.Pending })
                throw new StudioException(409, "Your studio profile is still being created, try again in a moment.");
        }
        return null; // stale or released: the creation path claims it and settles it
    }

    private async Task<string> CreateClientAsync(string identityName, string identity, NewClientDetails? details, CancellationToken ct)
    {
        var valid = await ValidateNewClientAsync(identityName, details, ct);
        var newId = "es" + Hex(identity, 22);

        // claim first: the store refuses a second concurrent creation for this shopper
        var (outcome, link) = await _claims.ClaimLinkAsync(identity, newId, valid.HomeLocationId, ct);
        switch (outcome)
        {
            case ClaimOutcome.Replay:
                return link.MindbodyClientId;
            case ClaimOutcome.InProgress:
            {
                var finished = await _claims.WaitForLinkAsync(identity, ct);
                if (finished is { State: StudioClientLink.Done })
                    return finished.MindbodyClientId;
                throw new StudioException(409, "Your studio profile is still being created, try again in a moment.");
            }
        }

        // We hold the claim. An earlier attempt may have died after the studio created the client (or the
        // local record was lost): the studio already knows this id, so link it instead of creating it twice.
        string? existing;
        try
        {
            existing = await FindClientAsync(newId, ct);
        }
        catch (StudioException)
        {
            await _claims.ReleaseLinkAsync(link);
            throw;
        }
        if (existing is not null)
        {
            await _claims.CompleteLinkAsync(link, existing, ct);
            return existing;
        }

        try
        {
            var response = await _gateway.WriteAsync((token, c) => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = valid.FirstName,
                    LastName = valid.LastName,
                    Email = valid.Email,
                    AddressLine1 = valid.Street,
                    City = valid.City,
                    State = valid.State,
                    PostalCode = valid.PostalCode,
                    BirthDate = valid.BirthDate,
                    MobilePhone = valid.Mobile,
                    ReferredBy = valid.HowHeard,
                    HomeLocation = new Location { Id = valid.HomeLocationId },
                    NewId = newId,
                    SendAccountEmails = false,
                    SendScheduleEmails = false,
                    SendPromotionalEmails = false,
                },
            }, cancellationToken: c), ct);

            var clientId = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(clientId))
                throw new StudioException(502, "The studio did not return the new client.", outcomeUnknown: true);

            await _claims.CompleteLinkAsync(link, clientId, ct);
            return clientId;
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // the studio may have created the client: look it up by the id we gave it
            using var settle = SettleBudget();
            string? found;
            try
            {
                found = await FindClientAsync(newId, settle.Token);
            }
            catch (StudioException)
            {
                _logger.LogError(ex, "Client creation outcome for {Identity} is unknown and could not be re-read; the claim stays pending", identity);
                throw new StudioException(503, "Your studio profile may or may not have been created; try again shortly.");
            }
            if (found is not null)
            {
                await _claims.CompleteLinkAsync(link, found, CancellationToken.None);
                return found;
            }
            await _claims.ReleaseLinkAsync(link);
            throw new StudioException(503, "The studio could not create your profile; try again.");
        }
        catch (StudioException)
        {
            await _claims.ReleaseLinkAsync(link); // the studio refused it: give the claim back
            throw;
        }
    }

    private async Task<string?> FindClientAsync(string clientId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = SiteId, Authorization = token, RequestClientIDs = [clientId],
        }, cancellationToken: c), ct);
        return response.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private sealed record ValidClient(string FirstName, string LastName, string? Email, string Street, string City, string State,
        string PostalCode, DateTimeOffset BirthDate, string Mobile, string HowHeard, int HomeLocationId);

    private async Task<ValidClient> ValidateNewClientAsync(string identityName, NewClientDetails? d, CancellationToken ct)
    {
        d ??= new NewClientDetails();
        var missing = new List<string>();
        if (d.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.HowHeard)) missing.Add("howHeard");
        if (missing.Count > 0)
            throw new StudioException(400, "A first booking needs the new-client details: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(d.DateOfBirth!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "dateOfBirth must be a past date written yyyy-MM-dd.");

        // the home location must be one of the studio's locations
        var (locations, _, locationsComplete) = await _gateway.ReadAllAsync(
            (token, offset, limit, c) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c),
            page => (page.Locations, page.PaginationResponse?.TotalResults), LookupPageCap, ct);
        if (locations.All(l => l.Id != d.HomeLocationId))
        {
            if (!locationsComplete)
                throw new StudioException(503, "The studio's locations could not be read in full, try again.");
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        }

        // how they heard of the studio must be one of the studio's own referral types
        var referrals = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = token }, cancellationToken: c), ct);
        var howHeard = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (howHeard is null)
            throw new StudioException(400, "howHeard must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        var email = await FindEmailAsync(identityName);
        var (first, last) = NamesFor(identityName, d);

        // anything else the studio insists on that we cannot supply is refused up front
        var required = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = token }, cancellationToken: c), ct);
        if (email is null && (required.RequiredClientFields ?? []).Any(f => string.Equals(f, "Email", StringComparison.OrdinalIgnoreCase)))
            throw new StudioException(400, "The studio requires an e-mail address and this account has none.");

        var zone = await _clock.GetZoneAsync(ct);
        return new ValidClient(first, last, email, d.StreetAddress!.Trim(), d.City!.Trim(), d.State!.Trim(), d.PostalCode!.Trim(),
            SiteClock.Wire(dob.ToDateTime(TimeOnly.MinValue)), d.MobilePhone!.Trim(), howHeard, d.HomeLocationId!.Value);
    }

    private async Task<string?> FindEmailAsync(string identityName)
    {
        var user = await _users.FindByNameAsync(identityName);
        if (!string.IsNullOrWhiteSpace(user?.Email)) return user.Email;
        return identityName.Contains('@') ? identityName : null;
    }

    /// <summary>The studio needs a first and last name; the shopper's identity has neither, so a first booking may carry them.</summary>
    private static (string First, string Last) NamesFor(string identityName, NewClientDetails d)
    {
        var first = d.FirstName?.Trim();
        var last = d.LastName?.Trim();
        if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last))
            return (first, last);

        var local = identityName.Split('@')[0];
        var parts = local.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        static string Title(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
        first = string.IsNullOrEmpty(first) ? Title(parts.Length > 0 ? parts[0] : "Shopper") : first;
        last = string.IsNullOrEmpty(last) ? (parts.Length > 1 ? Title(parts[^1]) : "Shopper") : last;
        return (first, last);
    }
}
