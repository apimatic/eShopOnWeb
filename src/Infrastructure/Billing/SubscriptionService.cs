using System;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IBillingReconciliation
{
    Task ReconcileAsync(CancellationToken cancellationToken);
}

internal sealed class SubscriptionService(MaxioGateway gateway, BillingClaimStore store, BillingSite site,
    TimeProvider clock, ILogger<SubscriptionService> logger) : ISubscriptionService, IBillingReconciliation
{
    private static readonly Meter Meter = new("eShop.Billing");
    private static readonly Counter<long> Duplicates = Meter.CreateCounter<long>("billing.duplicates_suppressed");
    private static readonly Counter<long> Recovered = Meter.CreateCounter<long>("billing.reconciled");
    private static readonly Histogram<double> PendingAge = Meter.CreateHistogram<double>("billing.pending_age", "s");

    private static string CustomerReference(string userId) => BillingClaim.Key("customer:" + userId);

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        RunAsync(gateway.ListOfferedAsync, cancellationToken);

    public Task<SubscriptionAccount> GetAccountAsync(string userId, CancellationToken cancellationToken) => RunAsync(async ct =>
    {
        var reference = CustomerReference(userId);
        var link = await store.ReadAsync(reference, ct);
        var id = await gateway.FindCustomerAsync(reference, ct);
        if (link?.ProviderId != null && link.ProviderId != id) throw new BillingException(BillingFailure.Conflict);
        var pending = await store.HasPendingAsync(reference, ct);
        if (id == null) return new SubscriptionAccount([], pending, false);
        return await gateway.ListSubscriptionsAsync(id.Value, pending, ct);
    }, cancellationToken);

    public Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken) =>
        RunAsync(async ct =>
        {
            var catalog = await gateway.ListOfferedAsync(ct);
            if (catalog.IsPartial) throw new BillingException(BillingFailure.CatalogIncomplete);
            if (!catalog.Plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.PlanUnavailable);

            var reference = CustomerReference(userId);
            var customer = await EnsureAsync(new BillingClaim
            {
                Site = site.Key, Reference = reference, CustomerReference = reference
            }, email, ct, cancellationToken);
            if (customer == null) return new Enrollment(null, false);

            var subscription = await EnsureAsync(new BillingClaim
            {
                Site = site.Key, Reference = BillingClaim.Key($"subscription:{reference}:{productHandle}"),
                CustomerReference = reference, CustomerId = customer.Id, ProductHandle = productHandle
            }, email, ct, cancellationToken);
            return new Enrollment(subscription?.Details, subscription?.Created == true);
        }, cancellationToken);

    private record Link(int Id, SubscriptionDetails? Details = null, bool Created = false);

    private async Task<Link?> FindAsync(BillingClaim claim, CancellationToken ct)
    {
        if (claim.ProductHandle == null)
        {
            var id = await gateway.FindCustomerAsync(claim.Reference, ct);
            return id.HasValue ? new Link(id.Value) : null;
        }
        var details = await gateway.FindSubscriptionAsync(claim, ct);
        return details == null ? null : new Link(details.Id, details);
    }

    private async Task<Link?> EnsureAsync(BillingClaim candidate, string email, CancellationToken ct, CancellationToken recovery)
    {
        var claim = await store.AcquireAsync(candidate, ct);
        var owner = claim.Attempt == candidate.Attempt;
        if (!owner)
        {
            Duplicates.Add(1);
            // Give a double-click the same confirmation while the first request completes.
            for (int i = 0; claim.ProviderId == null && i < 30; i++)
            {
                await Task.Delay(100, ct);
                var current = await store.ReadAsync(candidate.Reference, ct);
                if (current == null || current.Attempt != claim.Attempt) return null;
                claim = current;
            }
            if (claim.ProviderId == null) return null;
            if (claim.CustomerId != candidate.CustomerId) throw new BillingException(BillingFailure.Conflict);
        }

        Link? existing;
        try
        {
            existing = await FindAsync(claim, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch when (owner)
        {
            // No create was dispatched. This reservation is safe to release.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await store.ReleaseAsync(claim, cleanup.Token);
            throw;
        }
        if (!owner)
        {
            if (existing?.Id != claim.ProviderId) throw new BillingException(BillingFailure.Conflict);
            return existing;
        }
        if (existing != null)
        {
            await store.CompleteAsync(claim, existing.Id, recovery);
            return existing;
        }

        Link result;
        try
        {
            if (claim.ProductHandle == null)
                result = new(await gateway.CreateCustomerAsync(claim.Reference, email, ct));
            else
            {
                var details = await gateway.CreateSubscriptionAsync(claim, ct);
                result = new(details.Id, details, true);
            }
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            return await ResolveWriteAsync(claim, ex, recovery);
        }
        await store.CompleteAsync(claim, result.Id, recovery);
        return result;
    }

    private async Task<Link?> ResolveWriteAsync(BillingClaim claim, Exception error, CancellationToken ct)
    {
        var status = (int?)(error as ApiException)?.StatusCode;
        logger.LogWarning("Billing attempt {Attempt} needs reconciliation ({Status})", claim.Attempt, status);
        if (status is 400 or 401 or 403 or 404 or 429 || error is AuthSchemeException)
        {
            await store.ReleaseAsync(claim, ct);
            throw Translate(error);
        }

        // Even a 422 can be a reference collision. Never resend an ambiguous write.
        Link? found;
        try
        {
            found = await FindAsync(claim, ct);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            return null; // The persisted claim is picked up by the worker.
        }
        if (found != null)
        {
            await store.CompleteAsync(claim, found.Id, ct);
            Recovered.Add(1);
            return found;
        }
        if (status is 422 or 409)
        {
            await store.ReleaseAsync(claim, ct);
            throw Translate(error);
        }
        return null;
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        foreach (var claim in await store.DueAsync(cancellationToken))
        {
            var age = clock.GetUtcNow().UtcDateTime - claim.CreatedUtc;
            PendingAge.Record(age.TotalSeconds);
            try
            {
                await store.DeferAsync(claim, cancellationToken);
                var found = await FindAsync(claim, cancellationToken);
                if (found != null)
                {
                    await store.CompleteAsync(claim, found.Id, cancellationToken);
                    Recovered.Add(1);
                }
                else if (age > TimeSpan.FromMinutes(10))
                    logger.LogError("Billing attempt {Attempt} still unresolved", claim.Attempt);
            }
            catch (Exception ex) when (ex is SdkException or BillingException)
            {
                logger.LogWarning("Deferred billing reconciliation for {Attempt}", claim.Attempt);
            }
        }
    }

    private static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        work.CancelAfter(TimeSpan.FromSeconds(15)); // Leave time for a final lookup before the endpoint deadline.
        try { return await action(work.Token); }
        catch (SdkException ex) { throw Translate(ex); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
    }

    private static BillingException Translate(Exception ex) => new(ex switch
    {
        ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) => BillingFailure.Rejected,
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) => BillingFailure.Rejected,
        ApiException e => (int)e.StatusCode switch
        {
            400 or 422 => BillingFailure.Rejected,
            409 => BillingFailure.Conflict,
            429 or >= 500 => BillingFailure.Unavailable,
            _ => BillingFailure.InvalidResponse
        },
        SdkTimeoutException => BillingFailure.Timeout,
        SdkConnectionException => BillingFailure.Unavailable,
        _ => BillingFailure.InvalidResponse
    });
}
