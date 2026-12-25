using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class SubscriptionBilling(MaxioClient maxio, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200;

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var handle = options.Value.ProductFamilyHandle ?? "";
        var family = (await maxio.FindFamilyAsync(handle, ct))?.ProductFamily;
        if (family is not { Id: > 0 } || family.Handle != handle || family.ArchivedAt is not null)
            throw new MaxioException("The configured billing product family is not available.", 503);

        var currency = (await maxio.ReadSiteAsync(ct)).Site?.Currency;
        if (string.IsNullOrWhiteSpace(currency)) throw MaxioException.InvalidResponse();

        var plans = new List<SubscriptionPlanDto>();
        for (var page = 1; ; page++)
        {
            var rows = await maxio.ListProductsAsync(family.Id, page, PageSize, ct);
            foreach (var row in rows)
            {
                var product = row.Product ?? throw MaxioException.InvalidResponse();
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle)) continue;
                if (string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is not >= 0
                    || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
                    throw MaxioException.InvalidResponse();

                plans.Add(new(product.Handle, product.Name, product.Description, product.PriceInCents.Value,
                    currency, product.Interval.Value, product.IntervalUnit));
            }
            if (rows.Length < PageSize) break;
        }

        return new(plans);
    }

    public async Task<(SubscriptionDto Subscription, bool Created)?> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = Reference("eshop-subscription", customerReference + ":" + handle);
        var customer = await FindCustomerAsync(customerReference, ct);
        if (customer is not null)
        {
            var existing = await FindSubscriptionAsync(subscriptionReference, customer.Id, ct);
            if (existing is not null) return (await RefreshPendingAsync(existing, subscriptionReference, customer.Id, ct), false);
        }

        var product = (await maxio.FindProductAsync(handle, ct))?.Product;
        if (product is null || product.Handle != handle || product.ArchivedAt is not null
            || product.ProductFamily is not { ArchivedAt: null } family || family.Handle != options.Value.ProductFamilyHandle)
            return null;

        customer ??= await CreateCustomerAsync(user, customerReference, ct);
        try
        {
            var result = await maxio.CreateSubscriptionAsync(handle, customer.Id, subscriptionReference, ct);
            return (await RefreshPendingAsync(MapSignup(result, customer.Id, subscriptionReference), subscriptionReference, customer.Id, ct), true);
        }
        catch (MaxioException ex) when (ex.ShouldReconcile)
        {
            var existing = await FindSubscriptionAsync(subscriptionReference, customer.Id, ct);
            if (existing is null) throw;
            return (await RefreshPendingAsync(existing, subscriptionReference, customer.Id, ct), false);
        }
    }

    private async Task<SubscriptionDto> RefreshPendingAsync(SubscriptionDto subscription, string reference, long customerId, CancellationToken ct)
    {
        if (subscription.State != "pending") return subscription;

        // A concurrent POST can expose the row before Maxio finishes the initial assessment.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            foreach (var delay in new[] { 250, 500 })
            {
                await Task.Delay(delay, wait.Token);
                subscription = await FindSubscriptionAsync(reference, customerId, wait.Token)
                    ?? throw new MaxioException("Billing is temporarily unavailable. You can retry safely.", 503);
                if (subscription.State != "pending") break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Keep the last confirmed pending state when there isn't time for another read.
        }
        return subscription;
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), ct);
        if (customer is null) return new(Array.Empty<SubscriptionDto>());

        var rows = await maxio.ListSubscriptionsAsync(customer.Id, ct);
        return new(rows.Select(row => MapSubscription(row, customer.Id)).ToArray());
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new MaxioException("Your account needs an email address before it can subscribe.", 422);

        try
        {
            return CheckCustomer(await maxio.CreateCustomerAsync(user.Email, reference, ct), reference);
        }
        catch (MaxioException ex) when (ex.ShouldReconcile)
        {
            var existing = await FindCustomerAsync(reference, ct);
            if (existing is null) throw;
            return existing;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var found = await maxio.FindCustomerAsync(reference, ct);
        return found is null ? null : CheckCustomer(found, reference);
    }

    private async Task<SubscriptionDto?> FindSubscriptionAsync(string reference, long customerId, CancellationToken ct)
    {
        var found = await maxio.FindSubscriptionAsync(reference, ct);
        return found is null ? null : MapSignup(found, customerId, reference);
    }

    private static SubscriptionDto MapSignup(MaxioSubscriptionEnvelope envelope, long customerId, string reference)
    {
        var subscription = MapSubscription(envelope, customerId);
        if (envelope.Subscription?.Reference != reference || string.IsNullOrWhiteSpace(subscription.PlanHandle)
            || string.IsNullOrWhiteSpace(subscription.PlanName) || subscription.PriceInCents is null
            || string.IsNullOrWhiteSpace(subscription.Currency) || string.IsNullOrWhiteSpace(subscription.PaymentCollectionMethod))
            throw MaxioException.InvalidResponse();
        return subscription;
    }

    private static MaxioCustomer CheckCustomer(MaxioCustomerEnvelope envelope, string reference) =>
        envelope.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw MaxioException.InvalidResponse();

    private static SubscriptionDto MapSubscription(MaxioSubscriptionEnvelope envelope, long customerId)
    {
        if (envelope.Subscription is not { Id: > 0 } subscription || subscription.Customer?.Id != customerId
            || string.IsNullOrWhiteSpace(subscription.State))
            throw MaxioException.InvalidResponse();

        return new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State,
            subscription.NextAssessmentAt, subscription.PaymentCollectionMethod);
    }

    private static string CustomerReference(string userId) => Reference("eshop-customer", userId);

    // Stable, opaque business keys; Maxio enforces reference uniqueness site-wide on both resources.
    private static string Reference(string prefix, string value) =>
        $"{prefix}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()}";
}
