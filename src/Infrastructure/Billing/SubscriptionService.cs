using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class SubscriptionService(MaxioGateway gateway, BillingClaimStore store, CatalogContext db,
    IOptions<MaxioSettings> options, ILogger<SubscriptionService> logger) : ISubscriptionService, IBillingRecovery
{
    public async Task RecoverAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
        var pending = await db.BillingClaims.AsNoTracking().Where(c => c.Site == _settings.Site &&
            c.ProviderId == null && c.CheckedAt < cutoff).OrderBy(c => c.CheckedAt).Take(10).ToListAsync(ct);
        foreach (var claim in pending)
        {
            ct.ThrowIfCancellationRequested();
            try { await ReconcileAsync(claim, ct); }
            catch (Exception e) when (e is SdkException or BillingException)
            {
                logger.LogError("Billing reconciliation unavailable: {Kind}", e.GetType().Name);
                await store.CompleteAsync(claim, null, ct);
            }
        }
    }

    private readonly MaxioSettings _settings = options.Value;
    private static string CustomerReference(Shopper shopper) => "eshop-c-" + MaxioSettings.Hash(shopper.Id);
    private static readonly Enrollment Pending = new(null, false, true);

    public Task<SubscriptionPlans> ListPlansAsync(CancellationToken cancellationToken) =>
        RunAsync("plans", gateway.ListEligibleAsync, cancellationToken);

    public Task<MySubscriptions> ListMineAsync(Shopper shopper, CancellationToken cancellationToken) =>
        RunAsync<MySubscriptions>("account", async ct =>
        {
            var reference = CustomerReference(shopper);
            var pending = await db.BillingClaims.AsNoTracking().Where(c => c.Site == _settings.Site &&
                c.CustomerReference == reference && c.ProviderId == null).ToListAsync(ct);
            foreach (var claim in pending.Where(c => c.CheckedAt < DateTimeOffset.UtcNow.AddSeconds(-30)))
                await ReconcileAsync(claim, ct);
            var id = await gateway.LookupCustomerAsync(reference, ct);
            var subscriptions = id.HasValue ? await gateway.ListAsync(id.Value, reference, ct) : [];
            return new(subscriptions, pending.Any(c => c.ProviderId == null));
        }, cancellationToken);

    public Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken cancellationToken) =>
        RunAsync("subscribe", async ct =>
        {
            var catalog = await gateway.ListEligibleAsync(ct);
            if (catalog.IsTruncated) throw new BillingException(BillingFailure.IncompleteCatalog);
            if (catalog.Plans.Count(p => p.ProductHandle == productHandle) != 1)
                throw new BillingException(BillingFailure.InvalidPlan);

            var reference = CustomerReference(shopper);
            var customer = new BillingClaim { Site = _settings.Site, Reference = reference, CustomerReference = reference };
            var (id, _) = await EnsureAsync<int?>(customer,
                _ => gateway.LookupCustomerAsync(reference, ct),
                async () => await gateway.CreateCustomerAsync(reference, shopper.Email, ct), value => value!.Value, ct);
            if (id == null) return Pending;

            var family = _settings.ProductFamilyHandle;
            var intent = new BillingClaim
            {
                Site = _settings.Site, CustomerId = id, CustomerReference = reference, ProductHandle = productHandle,
                Reference = "eshop-s-" + MaxioSettings.Hash($"{reference}:{family.Length}:{family}:{productHandle}")
            };
            var (subscription, created) = await EnsureAsync<SubscriptionInfo?>(intent,
                requireReference => gateway.LookupEnrollmentAsync(intent, ct, requireReference),
                async () => await gateway.CreateSubscriptionAsync(intent, ct), value => value!.Id, ct);
            return subscription == null ? Pending : new Enrollment(subscription, created, false);
        }, cancellationToken);

    private async Task<(T? Value, bool Created)> EnsureAsync<T>(BillingClaim intent,
        Func<bool, Task<T>> lookup, Func<Task<T>> create, Func<T, int> getId, CancellationToken ct)
    {
        var (claim, acquired) = await store.TryClaimAsync(intent, ct);
        // Do not read a provider's in-progress signup as a completed one.
        if (!acquired && claim.ProviderId == null)
        {
            logger.LogWarning("Duplicate billing request while confirmation is pending");
            return (default, false);
        }
        T existing;
        try
        {
            existing = await lookup(false);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            // No write was dispatched. Do not strand a claim on a failed preflight.
            if (acquired) await store.ReleaseAsync(claim);
            throw;
        }
        if (existing != null)
        {
            if (claim.ProviderId == null) await store.CompleteAsync(claim, getId(existing), ct);
            else if (claim.ProviderId != getId(existing)) throw new BillingException(BillingFailure.InvalidResponse);
            return (existing, false);
        }
        // A local confirmation without a live match must never authorize another create.
        if (!acquired) throw new BillingException(BillingFailure.InvalidResponse);

        try
        {
            var result = await create();
            if (result == null) throw new BillingException(BillingFailure.InvalidResponse);
            await store.CompleteAsync(claim, getId(result), ct);
            return (result, true);
        }
        catch (Exception error) when (error is SdkException or BillingException or OperationCanceledException or DbUpdateException)
        {
            // Only definite refusals can free a key. A dropped response, malformed
            // success, deadline or uncertain server error is not proof of failure.
            logger.LogWarning("Billing write reconciliation: {Kind} {Status}", error.GetType().Name,
                (int?)(error as ApiException)?.StatusCode);
            bool refused = error is AuthSchemeException || error is ApiException api &&
                (int)api.StatusCode is 400 or 401 or 403 or 404 or 409 or 422 or 429;
            try
            {
                if (ct.IsCancellationRequested) return (default, false);
                var found = await lookup(true);
                if (found != null)
                {
                    if (claim.ProviderId == null) await store.CompleteAsync(claim, getId(found), ct);
                    return (found, false);
                }
            }
            catch (Exception failure) when (failure is SdkException or BillingException or OperationCanceledException or DbUpdateException)
            {
                if (!refused) return (default, false);
            }
            if (!refused) return (default, false);
            await store.ReleaseAsync(claim);
            throw;
        }
    }

    internal async Task ReconcileAsync(BillingClaim claim, CancellationToken ct)
    {
        var id = claim.ProductHandle == null
            ? await gateway.LookupCustomerAsync(claim.Reference, ct)
            : (await gateway.LookupEnrollmentAsync(claim, ct))?.Id;
        await store.CompleteAsync(claim, id, ct);
        if (id == null) logger.LogWarning("Billing write still pending reconciliation");
    }

    private async Task<T> RunAsync<T>(string operation, Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(operation == "subscribe" ? 25 : 10));
        long start = Stopwatch.GetTimestamp();
        try
        {
            var result = await run(deadline.Token);
            if (result is SubscriptionPlans { IsTruncated: true }) logger.LogWarning("Plan catalog is incomplete");
            logger.LogInformation("Billing {Operation} {Outcome} in {Elapsed} ms, trace {Trace}", operation,
                result is Enrollment { IsPending: true } ? "pending" : "completed",
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, Activity.Current?.TraceId);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (SdkException e)
        {
            int? status = (int?)(e as ApiException)?.StatusCode;
            logger.LogError("Billing {Operation} failed: {Kind} {Status}, trace {Trace}", operation, e.GetType().Name,
                status, Activity.Current?.TraceId);
            throw new BillingException(e switch
            {
                SdkTimeoutException => BillingFailure.Timeout,
                SdkConnectionException or AuthSchemeException => BillingFailure.Unavailable,
                _ when status is 401 or 403 or 429 or >= 500 => BillingFailure.Unavailable,
                _ when status is 400 or 409 or 422 => BillingFailure.Rejected,
                _ => BillingFailure.InvalidResponse
            });
        }
    }
}
