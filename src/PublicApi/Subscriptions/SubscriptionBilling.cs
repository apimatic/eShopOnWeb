using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(ApplicationUser user, CancellationToken ct);
    Task<EnrollmentResult> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken ct);
}

internal sealed class SubscriptionBilling(MaxioClient maxio, EnrollmentGuard guard, IHostEnvironment environment,
    JwtSigningKey signingKey) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var plans = new List<SubscriptionPlan>();
        await foreach (var product in ListAvailableProductsAsync(ct))
            plans.Add(new SubscriptionPlan(product.Handle!, product.Name, product.PriceInCents!.Value,
                site.Currency, product.Interval!.Value, product.IntervalUnit!));
        return plans;
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        CheckEnvironment();
        if (environment.IsDevelopment())
            await ReadSiteAsync(ct);
        var reference = CustomerReference(user);
        var customer = await FindCustomerAsync(reference, ct);
        if (customer is null)
            return [];

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Select(x => ToSubscription(x?.Subscription, reference, customer.Id)).ToArray();
    }

    public async Task<EnrollmentResult> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var customerReference = CustomerReference(user);
        // One enrollment per Identity user and plan handle. Never key on email
        // or on Maxio product IDs, which may change after a catalog re-seed.
        var reference = "eshop-sub-" + Digest($"{customerReference}\n{planHandle}");
        async Task<ShopperSubscription?> FindExistingAsync()
        {
            var existing = await maxio.FindSubscriptionAsync(reference, ct);
            return existing is null ? null : ToSubscription(existing, customerReference, expectedReference: reference);
        }

        if (await FindExistingAsync() is { } existing)
            return new(existing);

        Product? plan = null;
        await foreach (var product in ListAvailableProductsAsync(ct))
        {
            if (StringComparer.Ordinal.Equals(planHandle, product.Handle))
            {
                plan = product;
                break;
            }
        }
        if (plan is null)
            return new(null, Error: EnrollmentError.PlanNotFound);
        if (string.IsNullOrWhiteSpace(user.Email))
            return new(null, Error: EnrollmentError.EmailRequired);

        var enrollment = await guard.TryReserveAsync(Digest(FormattableString.Invariant($"{site.Id}\n{reference}")), ct);
        if (enrollment is null)
        {
            // Another request won the write, or a previous write has an unknown
            // outcome. Reconcile in Maxio; a lookup miss is not permission to POST.
            return await FindExistingAsync() is { } recorded
                ? new(recorded)
                : new(null, Error: EnrollmentError.Pending);
        }

        Customer customer;
        try
        {
            customer = await EnsureCustomerAsync(user, customerReference, ct);
        }
        catch
        {
            // No subscription write has started; it is safe to release even
            // if Maxio's uniquely referenced customer was created.
            await guard.ReleaseAsync(enrollment, CancellationToken.None);
            throw;
        }

        try
        {
            // This is a cardless flow. Remittance bills by invoice rather than
            // attempting to capture a signup charge with no payment profile.
            var created = await maxio.CreateSubscriptionAsync(new CreateSubscription(plan.Handle!, customer.Id, reference, "remittance"), ct);
            return new(ToSubscription(created, customerReference, customer.Id, reference), Created: true);
        }
        catch (MaxioException ex)
        {
            if (await FindExistingAsync() is { } recovered)
                return new(recovered);
            if (ex.Rejected)
            {
                // An explicit enrollment validation failure, not a timeout/5xx.
                await guard.ReleaseAsync(enrollment, ct);
                return new(null, Error: EnrollmentError.Rejected);
            }
            throw;
        }
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        CheckEnvironment();
        var site = await maxio.ReadSiteAsync(ct);
        if (site is null || site.Id <= 0 || string.IsNullOrWhiteSpace(site.Currency))
            throw new MaxioException("readSite");
        if (environment.IsDevelopment() && !site.Test)
            throw new MaxioException("sandboxRequired");
        return site;
    }

    private void CheckEnvironment()
    {
        if (!environment.IsDevelopment() && !signingKey.IsConfigured)
            throw new MaxioException("configuration");
    }

    private async IAsyncEnumerable<Product> ListAvailableProductsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            var batch = await maxio.ListProductsAsync(page, ct);
            foreach (var entry in batch)
            {
                if (entry?.Product is not { Id: > 0 } product)
                    throw new MaxioException("listProductsForProductFamily");
                if (product.ArchivedAt is null && product.RequireCreditCard == false &&
                    !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name) &&
                    product.PriceInCents is >= 0 && product.Interval is > 0 && !string.IsNullOrWhiteSpace(product.IntervalUnit))
                {
                    yield return product;
                }
            }
            if (batch.Length < MaxioClient.PageSize)
                yield break;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(reference, ct);
        return customer is null ? null : ValidateCustomer(customer, reference);
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        if (await FindCustomerAsync(reference, ct) is { } customer)
            return customer;
        try
        {
            // eShopOnWeb Identity has no name fields; Maxio requires both.
            return ValidateCustomer(await maxio.CreateCustomerAsync(new CreateCustomer("eShop", "Shopper", user.Email!, reference), ct), reference);
        }
        catch (MaxioException)
        {
            // A competing insert can return 422, or the original response can
            // be lost. Maxio enforces uniqueness on this customer reference.
            if (await FindCustomerAsync(reference, ct) is { } recovered)
                return recovered;
            throw;
        }
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new MaxioException("customerResponse");

    private static ShopperSubscription ToSubscription(Subscription? value, string customerReference,
        int? customerId = null, string? expectedReference = null)
    {
        if (value is not { Id: > 0, Customer.Id: > 0 } || value.Customer.Reference != customerReference ||
            string.IsNullOrWhiteSpace(value.State) || (customerId.HasValue && value.Customer.Id != customerId) ||
            (expectedReference is not null && value.Reference != expectedReference))
        {
            throw new MaxioException("subscriptionResponse");
        }

        return new ShopperSubscription(value.Id, value.Product?.Handle, value.Product?.Name,
            value.ProductPriceInCents ?? value.Product?.PriceInCents, value.Currency, value.State, value.NextAssessmentAt);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

