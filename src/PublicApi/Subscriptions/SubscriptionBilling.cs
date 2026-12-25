using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBilling(MaxioBillingGateway gateway, BillingClaimStore claims, ILogger<SubscriptionBilling> logger)
{
    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct) =>
        await gateway.ListPlansAsync((await gateway.VerifySiteAsync(ct)).Currency, ct);

    public async Task<EnrollmentResult> EnrollAsync(ApplicationUser shopper, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingFailure(400, "A plan handle is required.");
        var site = await gateway.VerifySiteAsync(ct);
        var offers = await gateway.ListPlansAsync(site.Currency, ct);
        if (offers.IsPartial) throw new BillingFailure(503, "Plan availability could not be verified. Try again later.");
        var plan = offers.Items.SingleOrDefault(p => p.Handle == handle)
            ?? throw new BillingFailure(400, "This plan is not available for enrollment.");
        var owner = claims.OwnerKey(shopper.Id);
        var customer = await ResolveCustomerAsync(owner, shopper.Email, ct);
        if (customer is null) return new(null);

        var claim = claims.NewClaim(owner, plan.Handle, customer);
        var existing = await gateway.FindSubscriptionAsync(claim.Reference, ct);
        if (existing is not null) return new(VerifyEnrollment(claim, existing, exactReference: true));

        // The database, not the preceding read, decides which caller may send the write.
        if (!await claims.TryInsertAsync(claim, ct))
        {
            var winner = await claims.FindAsync(claim.Reference, ct);
            if (winner is null) return new(null);
            var match = await FindEnrollmentAsync(winner, ct);
            if (match is null) return new(null);
            await claims.CompleteAsync(winner, match.Id, ct);
            return new(match);
        }

        SubscriptionDetails result;
        try
        {
            var subscription = await gateway.CreateSubscriptionAsync(customer.Value, plan.Handle, claim.Reference, site.CollectionMethod, ct);
            result = VerifyEnrollment(claim, subscription, exactReference: false);
        }
        catch (BillingFailure failure)
        {
            // A successful re-read wins over a failure response; an inconclusive read never authorizes another POST.
            var (match, checkedProvider) = await TryReadAfterFailureAsync(() => FindEnrollmentAsync(claim, ct), ct);
            if (match is not null)
            {
                await claims.CompleteAsync(claim, match.Id, ct);
                return new(match);
            }
            if (failure.Definitive && (failure.Status != 422 || checkedProvider))
            {
                await claims.ReleaseAsync(claim, ct);
                throw;
            }
            LogPending("subscription", failure.UpstreamStatus);
            return new(null);
        }
        await claims.CompleteAsync(claim, result.Id, ct);
        return new(result, Created: true);
    }

    private async Task<int?> ResolveCustomerAsync(string owner, string? email, CancellationToken ct)
    {
        var found = await gateway.FindCustomerAsync(owner, ct);
        if (found is not null) return found;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingFailure(422, "An account email is required to subscribe.");

        var claim = claims.NewClaim(owner);
        if (!await claims.TryInsertAsync(claim, ct))
        {
            var winner = await claims.FindAsync(owner, ct);
            if (winner is null) return null;
            found = await gateway.FindCustomerAsync(owner, ct);
            if (found is not null) await claims.CompleteAsync(winner, found.Value, ct);
            return found;
        }

        int customerId;
        try { customerId = await gateway.CreateCustomerAsync(owner, email, ct); }
        catch (BillingFailure failure)
        {
            var (match, _) = await TryReadAfterFailureAsync(async () =>
            {
                var id = await gateway.FindCustomerAsync(owner, ct);
                return id is null ? null : new CustomerMatch(id.Value);
            }, ct);
            if (match is not null) customerId = match.Id;
            else if (failure.Definitive)
            {
                await claims.ReleaseAsync(claim, ct);
                throw;
            }
            else
            {
                LogPending("customer", failure.UpstreamStatus);
                return null;
            }
        }
        await claims.CompleteAsync(claim, customerId, ct);
        return customerId;
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(string userId, CancellationToken ct)
    {
        await gateway.VerifySiteAsync(ct);
        var owner = claims.OwnerKey(userId);
        var pending = await claims.PendingForAsync(owner, ct);
        var customer = await gateway.FindCustomerAsync(owner, ct);
        if (customer is not null)
        {
            var customerClaim = pending.SingleOrDefault(x => x.PlanHandle is null);
            if (customerClaim is not null) await claims.CompleteAsync(customerClaim, customer.Value, ct);
        }
        var page = customer is null ? new BillingPage<Subscription>(Array.Empty<Subscription>(), false)
            : await gateway.ListSubscriptionsAsync(customer.Value, ct);
        var remaining = pending.Where(x => x.PlanHandle is not null).ToList();
        foreach (var claim in remaining.ToArray())
        {
            var match = page.Items.SingleOrDefault(s => s.Reference == claim.Reference);
            if (match is null) continue;
            await claims.CompleteAsync(claim, VerifyEnrollment(claim, match, exactReference: true).Id, ct);
            remaining.Remove(claim);
        }
        return new(page.Items.Select(MaxioBillingGateway.Project).ToArray(), page.IsPartial,
            remaining.Select(x => x.PlanHandle!).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    public async Task ReconcileClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        int? id = claim.PlanHandle is null ? await gateway.FindCustomerAsync(claim.Reference, ct)
            : (await FindEnrollmentAsync(claim, ct))?.Id;
        if (id is not null) await claims.CompleteAsync(claim, id.Value, ct);
        else await claims.DeferAsync(claim, ct);
    }

    private async Task<SubscriptionDetails?> FindEnrollmentAsync(BillingClaim claim, CancellationToken ct)
    {
        var byReference = await gateway.FindSubscriptionAsync(claim.Reference, ct);
        if (byReference is not null) return VerifyEnrollment(claim, byReference, exactReference: true);
        if (claim.CustomerId is not > 0) throw MaxioBillingGateway.BadResponse();

        var page = await gateway.ListSubscriptionsAsync(claim.CustomerId.Value, ct);
        if (page.IsPartial) throw new BillingFailure(503, "Enrollment could not yet be verified.");
        var matchingPlan = page.Items.Where(s => s.Product?.Handle == claim.PlanHandle).ToArray();
        if (matchingPlan.Length == 0) return null;
        if (matchingPlan.Length != 1) throw MaxioBillingGateway.BadResponse();
        return VerifyEnrollment(claim, matchingPlan[0], exactReference: false);
    }

    private static SubscriptionDetails VerifyEnrollment(BillingClaim claim, Subscription item, bool exactReference)
    {
        if (item.Customer?.Id != claim.CustomerId || item.Product?.Handle != claim.PlanHandle ||
            (claim.ProviderId is not null && claim.ProviderId != item.Id) ||
            ((exactReference || !string.IsNullOrEmpty(item.Reference)) && item.Reference != claim.Reference))
            throw MaxioBillingGateway.BadResponse();
        return MaxioBillingGateway.Project(item);
    }

    private static async Task<(T? Match, bool CheckedProvider)> TryReadAfterFailureAsync<T>(Func<Task<T?>> read, CancellationToken ct)
        where T : class
    {
        if (ct.IsCancellationRequested) return (null, false);
        try { return (await read(), true); }
        catch (BillingFailure) { return (null, false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (null, false); }
    }

    private void LogPending(string operation, int? status) => logger.LogWarning(
        "Billing {Operation} outcome is pending reconciliation; upstream status: {UpstreamStatus}", operation, status);

    private sealed record CustomerMatch(int Id);
}
