using System.Diagnostics;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class SubscriptionService(MaxioGateway gateway, BillingClaimStore store,
    ILogger<SubscriptionService> logger) : ISubscriptionService
{
    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct) =>
        GuardAsync(() => gateway.PlansAsync(ct));

    public Task<IReadOnlyList<ShopperSubscription>> ListMineAsync(string userId, CancellationToken ct) =>
        GuardAsync<IReadOnlyList<ShopperSubscription>>(async () =>
        {
            var customer = await gateway.CustomerAsync(BillingClaimStore.CustomerReference(userId), ct);
            return customer.HasValue ? await gateway.MineAsync(customer.Value, ct) : [];
        });

    public Task<ShopperSubscription> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct) =>
        GuardAsync(async () =>
        {
            var plans = await gateway.PlansAsync(ct);
            if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.InvalidPlan);

            var customer = await EnsureAsync(store.NewClaim(userId), email, ct);
            var enrollment = await EnsureAsync(store.NewClaim(userId, customer.Id, productHandle), email, ct);
            return enrollment.Subscription!;
        });

    private sealed record Outcome(int Id, ShopperSubscription? Subscription = null);

    private async Task<Outcome?> LookupAsync(BillingClaim claim, bool reconcile, CancellationToken ct)
    {
        if (claim.CustomerId == null)
        {
            var id = await gateway.CustomerAsync(claim.Reference, ct);
            return id.HasValue ? new Outcome(id.Value) : null;
        }
        var subscription = await gateway.FindAsync(claim, reconcile, ct);
        return subscription == null ? null : new Outcome(subscription.Id, subscription);
    }

    private async Task<Outcome> EnsureAsync(BillingClaim claim, string email, CancellationToken ct)
    {
        var kind = claim.CustomerId == null ? "customer" : "subscription";
        var existing = await LookupAsync(claim, false, ct);
        if (existing != null)
        {
            logger.LogInformation("Reusing billing {Kind}", kind);
            return existing;
        }
        if (!await store.TryAcquireAsync(claim, ct))
        {
            logger.LogWarning("Concurrent or unresolved billing {Kind} claim", kind);
            return await LookupAsync(claim, true, ct) ?? throw new BillingException(BillingFailure.Pending);
        }

        // Recheck under the committed claim. No transaction is held while waiting for Maxio.
        try
        {
            existing = await LookupAsync(claim, false, ct);
        }
        catch
        {
            // No write was dispatched. A cancelled lookup must not permanently block this shopper.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await store.ReleaseAsync(claim, cleanup.Token);
            throw;
        }

        Outcome result;
        try
        {
            if (existing != null) result = existing;
            else if (claim.CustomerId == null)
                result = new Outcome(await gateway.CreateCustomerAsync(claim.Reference, email, ct));
            else
            {
                var subscription = await gateway.CreateSubscriptionAsync(claim, ct);
                result = new Outcome(subscription.Id, subscription);
            }
        }
        catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
        {
            // Dispatch may have succeeded even when the response is lost or not deserializable.
            logger.LogWarning("Checking {Kind} outcome after {Failure} (HTTP {Status})", kind,
                ex.GetType().Name, (int?)(ex as ApiException)?.StatusCode);
            var refused = ex is AuthSchemeException || ex is ApiException api &&
                (int)api.StatusCode is 400 or 401 or 403 or 404 or 422 or 429;
            Outcome? recovered = null;
            try
            {
                recovered = await LookupAsync(claim, true, ct);
            }
            catch (Exception lookup) when (lookup is SdkException or BillingException or OperationCanceledException)
            {
                throw new BillingException(BillingFailure.Pending);
            }
            if (recovered == null)
            {
                if (!refused) throw new BillingException(BillingFailure.Pending);
                await store.ReleaseAsync(claim, ct);
                throw;
            }
            result = recovered;
        }

        try
        {
            await store.CompleteAsync(claim, result.Id, ct);
        }
        catch (Exception ex)
        {
            // Provider state was verified. The committed claim remains blocked for the sweep.
            logger.LogError("Could not record confirmed billing attempt {Attempt}: {Failure}", claim.Attempt, ex.GetType().Name);
            throw new BillingException(BillingFailure.Pending);
        }
        logger.LogInformation("Confirmed billing {Kind}", kind);
        return result;
    }

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        foreach (var claim in await store.DueAsync(ct))
        {
            // Schedule before I/O so a consistently failing row cannot starve the rest of the batch.
            await store.DeferAsync(claim, ct);
            try
            {
                var found = await LookupAsync(claim, true, ct);
                if (found != null)
                {
                    await store.CompleteAsync(claim, found.Id, ct);
                    continue;
                }
            }
            catch (Exception e) when (e is SdkException or BillingException) { }
            logger.LogError("Billing attempt {Attempt} still unresolved after {Checks} checks", claim.Attempt, claim.Checks);
        }
    }

    private async Task<T> GuardAsync<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (SdkException ex)
        {
            var status = (int?)(ex as ApiException)?.StatusCode;
            logger.LogError("Billing request {TraceId} failed: {Failure} (HTTP {Status})",
                Activity.Current?.TraceId, ex.GetType().Name, status);
            throw new BillingException(ex switch
            {
                SdkTimeoutException => BillingFailure.Timeout,
                SdkConnectionException => BillingFailure.Unavailable,
                _ when status is 429 or 503 => BillingFailure.Unavailable,
                _ when status is 400 or 422 => BillingFailure.Rejected,
                _ => BillingFailure.InvalidResponse
            });
        }
    }
}
