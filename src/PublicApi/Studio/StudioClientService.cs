using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client, given with a shopper's first booking.</summary>
public record StudioClientDetails(string? FirstName, string? LastName, string? AddressLine1, string? City, string? State, string? PostalCode,
    DateOnly? BirthDate, string? MobilePhone, string? ReferredBy, int? HomeLocationId);

/// <summary>
/// A signed-in shopper is a client of the studio, created once. The shopper's row in StudioClients is the claim:
/// its primary key is refused for a second concurrent first booking, which then waits for the first and carries on
/// with the same studio client. When the studio refuses the create because the client now exists, the client is
/// looked up again by the same reference (first name, last name, email) and used.
/// </summary>
public sealed class StudioClientService
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UnknownLease = TimeSpan.FromSeconds(30);

    private readonly MindbodyGateway _gateway;
    private readonly StudioReadService _read;
    private readonly StudioStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(MindbodyGateway gateway, StudioReadService read, StudioStore store, TimeProvider time, ILogger<StudioClientService> logger)
    {
        _gateway = gateway;
        _read = read;
        _store = store;
        _time = time;
        _logger = logger;
    }

    private Task<T> Db<T>(Func<CatalogContext, Task<T>> work) => _store.Db(work);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The studio client id already stored for a shopper (never from the request), or null.</summary>
    public async Task<string?> GetStoredClientIdAsync(string userKey) =>
        await Db(c => c.StudioClients.AsNoTracking().Where(x => x.UserKey == userKey && x.Status == StudioStates.Ready).Select(x => x.MindbodyClientId).FirstOrDefaultAsync());

    /// <summary>Returns the studio client id of a shopper, creating the client with the first booking's details if none exists.</summary>
    public async Task<string> EnsureClientAsync(string userKey, string email, StudioClientDetails? details, CancellationToken ct)
    {
        while (true)
        {
            var row = await Db(c => c.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserKey == userKey, ct));

            if (row is { Status: StudioStates.Ready, MindbodyClientId: not null })
                return row.MindbodyClientId;

            if (row is null)
            {
                var checkedDetails = await ValidateAsync(details, ct); // before the claim: a bad request never takes one
                if (!await TryInsertAsync(userKey, checkedDetails.HomeLocationId!.Value))
                    continue; // another request claimed it first: wait for it below
                return await CreateAsync(userKey, email, checkedDetails, ct);
            }

            if (row.LeaseUntilUtc < Now && await TryTakeoverAsync(userKey, row.LeaseUntilUtc))
            {
                // the first request died or lost its connection: settle it, with the details this request carries
                var checkedDetails = await ValidateAsync(details, ct);
                return await CreateAsync(userKey, email, checkedDetails, ct);
            }

            await WaitAsync(ct, "Your studio profile is still being created; try again in a moment.");
        }
    }

    private Task<bool> TryInsertAsync(string userKey, int locationId) =>
        _store.TryInsertAsync(new StudioClient { UserKey = userKey, Status = StudioStates.Creating, HomeLocationId = locationId, LeaseUntilUtc = Now + Lease }); // the primary key refuses a second claim

    private Task<bool> TryTakeoverAsync(string userKey, DateTime oldLease) =>
        _store.MutateAsync(c => c.StudioClients.FirstOrDefaultAsync(x => x.UserKey == userKey),
            x => x.LeaseUntilUtc == oldLease && x.Status != StudioStates.Ready,
            x => { x.LeaseUntilUtc = Now + Lease; x.Status = StudioStates.Creating; });

    private Task Release(string userKey) =>
        _store.DeleteAsync(c => c.StudioClients.FirstOrDefaultAsync(x => x.UserKey == userKey), x => x.Status != StudioStates.Ready);

    private static async Task WaitAsync(CancellationToken ct, string inProgress)
    {
        try { await Task.Delay(200, ct); }
        catch (OperationCanceledException) { throw new StudioException(409, inProgress); }
        if (ct.IsCancellationRequested) throw new StudioException(409, inProgress);
    }

    // ------------------------------------------------------------ validation: values come from the studio's own lists

    private async Task<StudioClientDetails> ValidateAsync(StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, bool ok) { if (!ok) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(d?.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d?.LastName));
        Need("addressLine1", !string.IsNullOrWhiteSpace(d?.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d?.City));
        Need("state", !string.IsNullOrWhiteSpace(d?.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d?.PostalCode));
        Need("birthDate", d?.BirthDate is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d?.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d?.ReferredBy));
        Need("homeLocationId", d?.HomeLocationId is not null);
        if (missing.Count > 0)
            throw new StudioException(400, $"Your first booking needs these details to create your studio profile: {string.Join(", ", missing)}.");

        if (d!.BirthDate > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "birthDate cannot be in the future.");

        // the home location must be one of the studio's locations
        var locations = await StudioReadService.Walk<Location>(async offset =>
        {
            var r = await _gateway.Read(c => c.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization, RequestLimit = StudioReadService.PageSize, RequestOffset = offset,
            }, c.Options, c.Ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!locations.Items.Any(l => l.Id == d.HomeLocationId))
        {
            if (!locations.IsComplete) throw new StudioException(503, "The studio locations could not be verified; try again.");
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        }

        // "how did you hear of us" must be one of the studio's own referral types
        var referrals = await _gateway.Read(c => c.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization,
        }, c.Options, c.Ct), ct);
        var types = referrals.ReferralTypes ?? [];
        var matched = types.FirstOrDefault(t => string.Equals(t, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (matched is null)
            throw new StudioException(400, $"referredBy must be one of: {string.Join(", ", types)}.");

        // every field the studio requires of a new client must be supplied
        var required = await _gateway.Read(c => c.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization,
        }, c.Options, c.Ct), ct);
        var supplied = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["FirstName"] = true, ["LastName"] = true, ["AddressLine1"] = true, ["City"] = true, ["State"] = true, ["PostalCode"] = true,
            ["BirthDate"] = true, ["MobilePhone"] = true, ["ReferredBy"] = true, ["HomeLocation"] = true, ["Email"] = true,
        };
        var unsupplied = (required.RequiredClientFields ?? []).Where(f => !supplied.ContainsKey(f)).ToList();
        if (unsupplied.Count > 0)
            throw new StudioException(409, $"The studio requires {string.Join(", ", unsupplied)} of new clients, which this app cannot collect.");

        return d with { ReferredBy = matched, FirstName = d.FirstName!.Trim(), LastName = d.LastName!.Trim() };
    }

    // ------------------------------------------------------------ the claim is held: find or create at the studio

    private async Task<string> CreateAsync(string userKey, string email, StudioClientDetails d, CancellationToken ct)
    {
        try
        {
            var existing = await FindDuplicateAsync(d.FirstName!, d.LastName!, email, ct);
            var id = existing ?? await AddClientAsync(email, d, ct);
            await _store.MutateAsync(c => c.StudioClients.FirstOrDefaultAsync(x => x.UserKey == userKey), _ => true,
                x => { x.Status = StudioStates.Ready; x.MindbodyClientId = id; x.HomeLocationId = d.HomeLocationId!.Value; });
            return id;
        }
        catch (StudioException)
        {
            await Release(userKey); // the studio refused (or could not be reached before acting): free the claim
            throw;
        }
        catch (OperationCanceledException)
        {
            await Release(userKey);
            throw;
        }
    }

    private async Task<string?> FindDuplicateAsync(string first, string last, string email, CancellationToken ct)
    {
        var r = await _gateway.Read(c => c.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization,
            RequestFirstName = first, RequestLastName = last, RequestEmail = email,
        }, c.Options, c.Ct), ct);
        return (r.ClientDuplicates ?? []).FirstOrDefault(x =>
            !string.IsNullOrEmpty(x.Id)
            && string.Equals(x.FirstName, first, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.LastName, last, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> AddClientAsync(string email, StudioClientDetails d, CancellationToken ct)
    {
        try
        {
            var response = await _gateway.Write("AddClient", c => c.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new AddClientRequest
                {
                    FirstName = d.FirstName!,
                    LastName = d.LastName!,
                    Email = email,
                    AddressLine1 = d.AddressLine1,
                    City = d.City,
                    State = d.State,
                    PostalCode = d.PostalCode,
                    BirthDate = new DateTimeOffset(d.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone,
                    ReferredBy = d.ReferredBy,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                    SendAccountEmails = false,
                    SendPromotionalEmails = false,
                    SendScheduleEmails = false,
                },
            }, c.Options, c.Ct), ct);

            if (string.IsNullOrEmpty(response.Client?.Id))
                throw new StudioException(502, "The studio created the client but did not say who it is.");
            if (response.Status is not null && !response.Status.Equals("Success", StringComparison.OrdinalIgnoreCase))
                _logger.LogWarning("Studio client created with status {Status}", response.Status);
            return response.Client.Id;
        }
        catch (StudioException ex) when (ex.StatusCode is 400 or 409)
        {
            // refused: the client may exist already (a race, or another system created it). Read it again by the same reference.
            var winner = await FindDuplicateAsync(d.FirstName!, d.LastName!, email, ct);
            if (winner is null) throw;
            _logger.LogInformation("Studio client create refused; using the client that now exists");
            return winner;
        }
        catch (Exception ex) when (ex is UnknownOutcomeException or OperationCanceledException)
        {
            // the connection failed after the studio may have acted: settle it by looking the client up
            using var again = MindbodyGateway.CreateBudget(CancellationToken.None, TimeSpan.FromSeconds(5));
            try
            {
                var found = await FindDuplicateAsync(d.FirstName!, d.LastName!, email, again.Token);
                if (found is not null) return found;
            }
            catch (Exception) { /* the re-read failed too: the outcome stays unknown */ }
            throw new StudioException(504, "The studio did not confirm the profile; try again.", ex);
        }
    }
}
