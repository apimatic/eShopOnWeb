using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

public class MaxioSubscriptionService(MaxioClient client, AppIdentityDbContext identity) : ISubscriptionService
{
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.ProductsAsync(page, cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ArchivedAt != null || product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle)
                    || product.ProductFamily?.ArchivedAt != null || !InFamily(product)) continue;

                plans.Add(ToPlan(product, product.PriceInCents));
            }
            if (products.Length < MaxioClient.PageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ListAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);
        if (!plans.Any(plan => plan.Handle == productHandle))
            throw new BillingException(BillingFailure.PlanUnavailable);

        var reference = CustomerReference(userId);
        return await WithCustomerLockAsync(reference,
            () => EnrollAsync(reference, email, productHandle, cancellationToken), cancellationToken);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer != null) return customer;

        try
        {
            return await client.CreateCustomerAsync(reference, email, ct);
        }
        catch (BillingException)
        {
            // Maxio enforces unique customer references. A race or lost response may have created it.
            customer = await client.FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private async Task<Enrollment> EnrollAsync(string reference, string email, string handle, CancellationToken ct)
    {
        var customer = await EnsureCustomerAsync(reference, email, ct);
        var existing = await FindPlanAsync(customer, handle, ct);
        if (existing != null) return new Enrollment(existing, false);

        // Once dispatched, finish the bounded billing call under the lock even if the shopper disconnects.
        ct.ThrowIfCancellationRequested();
        var request = new CreateSubscription(customer.Id, handle, $"{reference}-{handle}");
        try
        {
            var subscription = await client.CreateSubscriptionAsync(request, CancellationToken.None);
            if (subscription.Product?.Handle != handle || !InFamily(subscription.Product))
                throw new BillingException(BillingFailure.InvalidResponse);
            return new Enrollment(ToSubscription(subscription, customer), true);
        }
        catch (BillingException)
        {
            // Reconcile an ambiguous POST by reading Maxio, never by replaying the write.
            existing = await FindPlanAsync(customer, handle, CancellationToken.None);
            if (existing == null) throw;
            return new Enrollment(existing, false);
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private bool InFamily(Product product) => product.ProductFamily == null || product.ProductFamily.Handle == client.Family;

    private async Task<ShopperSubscription?> FindPlanAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ListAsync(customer, ct)).FirstOrDefault(subscription => subscription.Plan.Handle == handle);

    private async Task<IReadOnlyList<ShopperSubscription>> ListAsync(Customer customer, CancellationToken ct)
    {
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in await client.SubscriptionsAsync(customer.Id, ct))
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Component-only subscriptions have no product and are outside this capability.
            if (subscription.Product is not { Handle: not null } product || !InFamily(product)) continue;
            subscriptions.Add(ToSubscription(subscription, customer));
        }
        return subscriptions;
    }

    private static ShopperSubscription ToSubscription(Subscription subscription, Customer customer)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) ||
            subscription.Customer?.Id != customer.Id ||
            (subscription.Customer.Reference != null && subscription.Customer.Reference != customer.Reference))
            throw new BillingException(BillingFailure.InvalidResponse);

        var product = subscription.Product!;
        return new ShopperSubscription(subscription.Id, ToPlan(product, subscription.ProductPriceInCents ?? product.PriceInCents),
            subscription.Currency, subscription.State, subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) || price == null ||
            product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, product.Interval, product.IntervalUnit);
    }

    // Subscription references are not documented as unique. Serialize the read/check/write
    // across API instances sharing SQL Server, without creating a second billing ledger.
    // The single-process in-memory provider only needs bounded local locks.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private async Task<Enrollment> WithCustomerLockAsync(string reference, Func<Task<Enrollment>> enroll, CancellationToken ct)
    {
        if (identity.Database.IsSqlServer())
        {
            try
            {
                await using var transaction = await identity.Database.BeginTransactionAsync(ct);
                await identity.Database.ExecuteSqlInterpolatedAsync($"""
                    DECLARE @result int;
                    EXEC @result = sys.sp_getapplock @Resource = {reference}, @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 15000;
                    IF @result < 0 THROW 51000, 'Billing lock unavailable.', 1;
                    """, ct);
                var result = await enroll();
                await transaction.CommitAsync(CancellationToken.None);
                return result;
            }
            catch (DbException)
            {
                throw new BillingException(BillingFailure.Unavailable);
            }
        }

        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(ct);
        try { return await enroll(); }
        finally { gate.Release(); }
    }
}
