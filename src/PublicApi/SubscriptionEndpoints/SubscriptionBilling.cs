using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(CatalogContext db, ILogger<SubscriptionBilling> logger,
    MaxioGateway? gateway = null)
{
    private MaxioGateway Gateway => gateway ?? throw new BillingRequestException(503, "Subscription billing is not configured.");

    public async Task<PlanList> GetPlansAsync(CancellationToken ct) =>
        await Gateway.ListPlansAsync(await Gateway.ReadSiteAsync(ct), ct);

    public async Task<(Enrollment Response, int Status)> SubscribeAsync(string userId, string? email,
        string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 255)
            throw new BillingRequestException(400, "A valid planHandle is required.");
        var site = await Gateway.ReadSiteAsync(ct);
        await ValidateOfferedPlanAsync(site, handle, ct);
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingRequestException(422, "Your account needs an email address before you can subscribe.");

        var customerReference = CustomerReference(userId);
        var customer = await RunClaimedAsync(NewClaim(site.Id, customerReference, customerReference),
            token => Gateway.FindCustomerAsync(customerReference, token),
            token => Gateway.CreateCustomerAsync(customerReference, email, token), id => id, ct);
        if (customer.Value is not int customerId) return Pending();

        var reference = SubscriptionReference(userId, handle);
        var subscription = await RunClaimedAsync(NewClaim(site.Id, reference, customerReference, handle, customerId),
            token => FindSubscriptionAsync(reference, customerId, handle, token),
            token => Gateway.CreateSubscriptionAsync(site, reference, customerId, handle, token),
            value => value?.View.Id, ct);
        if (subscription.Value is null) return Pending();
        return (new Enrollment(subscription.Created ? "created" : "existing", subscription.Value.View),
            subscription.Created ? 201 : 200);
    }

    public async Task<SubscriptionList> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var site = await Gateway.ReadSiteAsync(ct);
        var reference = CustomerReference(userId);
        var pending = await db.BillingClaims.Where(c => c.SiteId == site.Id &&
            c.CustomerReference == reference && c.ProviderId == null).ToListAsync(ct);
        var customerId = await Gateway.FindCustomerAsync(reference, ct);
        if (customerId is null)
            return new SubscriptionList([], false, pending.Any(c => c.PlanHandle is null),
                pending.Where(c => c.PlanHandle is not null).Select(c => c.PlanHandle!).ToArray());

        var page = await Gateway.ListSubscriptionsAsync(customerId.Value, ct);
        var owned = page.Items.Where(s => s.Reference == SubscriptionReference(userId, s.View.PlanHandle)).ToArray();
        var confirmed = owned.GroupBy(s => s.Reference, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().View.Id, StringComparer.Ordinal);
        foreach (var claim in pending)
        {
            if (claim.PlanHandle is null) claim.ProviderId = customerId;
            else if (claim.CustomerId == customerId && confirmed.TryGetValue(claim.Reference, out var id)) claim.ProviderId = id;
        }
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
        return new SubscriptionList(owned.Select(s => s.View).ToArray(), page.IsPartial, false,
            pending.Where(c => c.ProviderId is null).Select(c => c.PlanHandle!).OrderBy(x => x).ToArray());
    }

    private async Task<ProviderSubscription?> FindSubscriptionAsync(string reference, int customerId, string handle,
        CancellationToken ct)
    {
        var found = await Gateway.FindSubscriptionAsync(reference, customerId, handle, ct);
        if (found is not null) return found;

        var page = await Gateway.ListSubscriptionsAsync(customerId, ct);
        var matches = page.Items.Where(s => s.Reference == reference).Take(2).ToArray();
        if (page.IsPartial || matches.Length > 1 || (matches.Length == 1 && matches[0].View.PlanHandle != handle))
            throw new ProviderFailure("ListSubscriptions");
        return matches.SingleOrDefault();
    }

    private async Task ValidateOfferedPlanAsync(BillingSite site, string handle, CancellationToken ct)
    {
        var offers = await Gateway.ListPlansAsync(site, ct);
        if (offers.IsPartial || offers.Plans.Count(p => p.Handle == handle) > 1)
            throw new BillingRequestException(503, "The subscription catalog could not be verified.");
        if (!offers.Plans.Any(p => p.Handle == handle))
            throw new BillingRequestException(404, "This subscription plan is not available.");
    }

    private async Task<(T Value, bool Created)> RunClaimedAsync<T>(BillingClaim claim,
        Func<CancellationToken, Task<T>> lookup, Func<CancellationToken, Task<T>> create,
        Func<T, int?> identify, CancellationToken ct)
    {
        var ownsClaim = await TryClaimAsync(claim, ct);
        T existing;
        try { existing = await lookup(ct); }
        catch when (ownsClaim)
        {
            // Nothing has been dispatched. Release the claim even if the request disconnected.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ReleaseAsync(claim, cleanup.Token);
            throw;
        }

        if (identify(existing) is int existingId)
        {
            await CompleteAsync(claim, ownsClaim, existingId, ct);
            return (existing, false);
        }
        if (!ownsClaim) return (default!, false); // An earlier POST may still be in flight or have committed.

        T result;
        try { result = await create(ct); }
        catch (ProviderFailure failure)
        {
            T recovered;
            try { recovered = await lookup(ct); }
            catch (ProviderFailure)
            {
                // A failed read cannot establish absence. Keep the claim for /my-subscriptions.
                logger.LogWarning("Maxio billing outcome remains pending after {Operation}", failure.Operation);
                return (default!, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (default!, false); }

            if (identify(recovered) is int recoveredId)
            {
                await CompleteAsync(claim, true, recoveredId, ct);
                return (recovered, false);
            }
            if (failure.DefinitelyRejected)
            {
                await ReleaseAsync(claim, ct);
                throw;
            }
            logger.LogWarning("Maxio billing outcome remains pending after {Operation}", failure.Operation);
            return (default!, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (default!, false); }
        // An aborted request or an unsuccessful local save cannot revoke the committed claim.
        if (identify(result) is not int providerId) return (default!, false);
        await CompleteAsync(claim, true, providerId, ct);
        return (result, true);
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try { await db.SaveChangesAsync(ct); return true; }
        catch (Exception e) when (e is DbUpdateException || (e is ArgumentException && db.Database.IsInMemory()))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AsNoTracking().AnyAsync(c => c.SiteId == claim.SiteId && c.Reference == claim.Reference, ct))
                return false;
            throw;
        }
    }

    private async Task CompleteAsync(BillingClaim claim, bool ownsClaim, int id, CancellationToken ct)
    {
        var stored = ownsClaim ? claim : await db.BillingClaims.FindAsync([claim.SiteId, claim.Reference], ct);
        if (stored is not { ProviderId: null }) return;
        stored.ProviderId = id;
        await db.SaveChangesAsync(ct);
    }

    private async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Remove(claim);
        await db.SaveChangesAsync(ct);
    }

    private static BillingClaim NewClaim(int siteId, string reference, string customerReference,
        string? handle = null, int? customerId = null) => new()
    {
        SiteId = siteId, Reference = reference, CustomerReference = customerReference,
        PlanHandle = handle, CustomerId = customerId, CreatedAt = DateTimeOffset.UtcNow
    };

    private static (Enrollment, int) Pending() => (new Enrollment("pending", null), 202);
    private static string CustomerReference(string userId) => Reference("eshop-c-v1-", [userId]);
    private static string SubscriptionReference(string userId, string handle) => Reference("eshop-s-v1-", [userId, handle]);
    private static string Reference(string prefix, string[] parts) =>
        prefix + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();
}

internal sealed class BillingRequestException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
