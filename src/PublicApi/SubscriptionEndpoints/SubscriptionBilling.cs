using System;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record Enrollment(ShopperSubscription? Subscription, bool Created = false);

internal sealed class SubscriptionBilling(MaxioGateway maxio, BillingClaimStore store,
    IHostApplicationLifetime lifetime, ILogger<SubscriptionBilling> logger)
{
    internal async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct) =>
        await maxio.GetOfferSetAsync(await maxio.ReadSiteAsync(ct), ct);

    internal async Task<ShopperSubscriptionList> GetAccountAsync(string userId, CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var claim = await store.ReadAsync(Reference("sub", site.Name, userId), ct);
        var customerRef = Reference("cus", site.Name, userId);
        var customer = await maxio.FindCustomerAsync(customerRef, ct);
        var subscription = customer is { } id ? await FindSubscriptionAsync(site, userId, id, ct) : null;
        if (subscription is not null && claim is not null) await ConfirmAsync(claim, subscription, ct);
        if (subscription is null && claim?.ProviderId is not null) throw MaxioGateway.InvalidResponse();
        return new ShopperSubscriptionList(subscription is null ? [] : [subscription], subscription is null && claim is not null);
    }

    internal async Task<Enrollment> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var reference = Reference("sub", site.Name, user.Id);
        var existing = await store.ReadAsync(reference, ct);
        if (existing is not null) return await ReplayAsync(site, existing, handle, ct);

        await ValidateOfferedPlanAsync(site, handle, ct);
        if (!HasEmail(user)) throw new BillingUnavailable(422, "An account email address is required to subscribe.");
        var claim = NewClaim(site, user.Id, "sub", handle);
        if (!await store.TryClaimAsync(claim, ct))
        {
            var winner = await store.ReadAsync(reference, ct);
            return winner is null ? new Enrollment(null) : await ReplayAsync(site, winner, handle, ct);
        }
        return await ContinueAsync(site, claim, user, ct);
    }

    private async Task ValidateOfferedPlanAsync(BillingSite site, string handle, CancellationToken ct)
    {
        var offers = await maxio.GetOfferSetAsync(site, ct);
        if (offers.IsPartial) throw new BillingUnavailable(503, "The subscription catalog is temporarily incomplete.");
        foreach (var plan in offers.Items)
            if (plan.PlanHandle == handle) return;
        throw new BillingUnavailable(422, "The requested plan is not available.");
    }

    private async Task<Enrollment> ReplayAsync(BillingSite site, BillingClaim claim, string handle, CancellationToken ct)
    {
        if (claim.PlanHandle != handle) throw new BillingUnavailable(409, "This account already has a different subscription enrollment.");
        try
        {
            var sub = await ReconcileSubscriptionAsync(site, claim, ct);
            if (sub is null && claim.ProviderId is not null) throw MaxioGateway.InvalidResponse();
            return new Enrollment(sub);
        }
        catch (BillingUnavailable) when (claim.ProviderId is null)
        {
            logger.LogWarning("Replay could not yet confirm a pending subscription");
            return new Enrollment(null);
        }
    }

    internal async Task<Enrollment> ContinueAsync(BillingSite site, BillingClaim claim, ApplicationUser user, CancellationToken ct)
    {
        // The intent is already durable. Failed dependencies therefore mean pending unless we know they refused.
        if (claim.Dispatched) return new Enrollment(await ReconcileSubscriptionAsync(site, claim, ct));
        try
        {
            var customer = await EnsureCustomerAsync(site, user, ct);
            if (customer is null) return new Enrollment(null);
            var prior = await FindSubscriptionAsync(site, user.Id, customer.Value, ct);
            if (prior is not null) return new Enrollment(await ConfirmAsync(claim, prior, ct));
            ct.ThrowIfCancellationRequested();
            if (!await store.TryDispatchAsync(claim, ct)) return new Enrollment(null);
            return await SendSubscriptionAsync(site, claim, customer.Value, ct);
        }
        catch (BillingUnavailable ex) when (!ex.Refused)
        {
            logger.LogWarning("Subscription enrollment is pending reconciliation");
            return new Enrollment(null);
        }
        catch (BillingUnavailable ex) when (ex.Refused && !claim.Dispatched)
        {
            using var settlement = SettlementBudget();
            await store.ReleaseAsync(claim, settlement.Token);
            throw;
        }
    }

    private async Task<int?> EnsureCustomerAsync(BillingSite site, ApplicationUser user, CancellationToken ct)
    {
        var claim = NewClaim(site, user.Id, "cus", null);
        var found = await maxio.FindCustomerAsync(claim.Reference, ct);
        var previous = await store.ReadAsync(claim.Reference, ct);
        if (found is { } existingId)
        {
            if (previous is { ProviderId: null }) await store.CompleteAsync(previous, existingId, ct);
            return existingId;
        }
        if (previous is not null || !HasEmail(user)) return null;
        ct.ThrowIfCancellationRequested();
        if (!await store.TryClaimAsync(claim, ct)) return await maxio.FindCustomerAsync(claim.Reference, ct);
        try
        {
            var id = await maxio.CreateCustomerAsync(claim.Reference, user.Email!, ct);
            using var settlement = SettlementBudget();
            await store.CompleteAsync(claim, id, settlement.Token);
            return id;
        }
        catch (Exception ex) when (ex is BillingUnavailable or OperationCanceledException)
        {
            using var settlement = SettlementBudget();
            int? id;
            try { id = await maxio.FindCustomerAsync(claim.Reference, settlement.Token); }
            catch (Exception readError) when (readError is BillingUnavailable or OperationCanceledException) { id = null; }
            if (id is { } value)
            {
                await store.CompleteAsync(claim, value, settlement.Token);
                return value;
            }
            if (ex is BillingUnavailable { Refused: true })
            {
                await store.ReleaseAsync(claim, settlement.Token);
                throw;
            }
            logger.LogWarning("Maxio customer create is pending reconciliation");
            return null;
        }
    }

    private async Task<Enrollment> SendSubscriptionAsync(BillingSite site, BillingClaim claim, int customerId, CancellationToken ct)
    {
        try
        {
            var sub = await maxio.CreateSubscriptionAsync(site, customerId, Reference("cus", site.Name, claim.UserId),
                claim.Reference, claim.PlanHandle!, ct);
            using var settlement = SettlementBudget();
            return new Enrollment(await ConfirmAsync(claim, sub, settlement.Token), true);
        }
        catch (Exception ex) when (ex is BillingUnavailable or OperationCanceledException)
        {
            using var settlement = SettlementBudget();
            ShopperSubscription? sub;
            try { sub = await ReconcileSubscriptionAsync(site, claim, settlement.Token); }
            catch (Exception readError) when (readError is BillingUnavailable or OperationCanceledException) { sub = null; }
            if (sub is not null) return new Enrollment(sub, true);
            if (ex is BillingUnavailable { Refused: true })
            {
                await store.ReleaseAsync(claim, settlement.Token);
                throw;
            }
            logger.LogWarning("Maxio subscription create is pending reconciliation");
            return new Enrollment(null);
        }
    }

    internal async Task<ShopperSubscription?> ReconcileSubscriptionAsync(BillingSite site, BillingClaim claim, CancellationToken ct)
    {
        var customerRef = Reference("cus", site.Name, claim.UserId);
        var customer = await maxio.FindCustomerAsync(customerRef, ct);
        if (customer is null) return null;
        var sub = await FindSubscriptionAsync(site, claim.UserId, customer.Value, ct);
        return sub is null ? null : await ConfirmAsync(claim, sub, ct);
    }

    internal async Task ResumeAsync(BillingSite site, BillingClaim claim, ApplicationUser? user, CancellationToken ct)
    {
        if (claim.Dispatched) { await ReconcileSubscriptionAsync(site, claim, ct); return; }
        if (user is null || !HasEmail(user))
        {
            await store.ReleaseAsync(claim, ct);
            return;
        }
        // An already dispatched subscription is only read back. Only a reserved intent may progress.
        try { await ValidateOfferedPlanAsync(site, claim.PlanHandle!, ct); }
        catch (BillingUnavailable ex) when (ex.Status == 422)
        {
            await store.ReleaseAsync(claim, ct);
            return;
        }
        await ContinueAsync(site, claim, user, ct);
    }

    private async Task<ShopperSubscription> ConfirmAsync(BillingClaim claim, ShopperSubscription sub, CancellationToken ct)
    {
        if (claim.ProviderId is { } id)
        {
            if (id != sub.Id) throw MaxioGateway.InvalidResponse();
        }
        else
        {
            if (sub.PlanHandle != claim.PlanHandle) throw MaxioGateway.InvalidResponse();
            if (await store.CompleteAsync(claim, sub.Id, ct)) logger.LogInformation("Subscription enrollment confirmed");
        }
        return sub;
    }

    private Task<ShopperSubscription?> FindSubscriptionAsync(BillingSite site, string userId, int customerId, CancellationToken ct) =>
        maxio.FindSubscriptionAsync(customerId, Reference("cus", site.Name, userId), Reference("sub", site.Name, userId), ct);

    private static bool HasEmail(ApplicationUser user) => MailAddress.TryCreate(user.Email, out var address) && address.Address == user.Email;

    private CancellationTokenSource SettlementBudget() => BillingDeadline.Start(lifetime.ApplicationStopping, 4);

    private static BillingClaim NewClaim(BillingSite site, string userId, string prefix, string? handle) => new()
    {
        Reference = Reference(prefix, site.Name, userId), Site = site.Name, UserId = userId,
        PlanHandle = handle, Dispatched = handle is null, CheckAfter = DateTimeOffset.UtcNow.AddSeconds(30)
    };

    private static string Reference(string prefix, string site, string userId) =>
        prefix + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"eshoponweb\n{site}\n{userId}"))).ToLowerInvariant();
}

internal static class BillingDeadline
{
    internal static CancellationTokenSource Start(CancellationToken ct, int seconds = 12)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(seconds));
        return linked;
    }
}
