using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionService(MaxioClient maxio, IOptions<MaxioOptions> options)
{
    internal async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var productsTask = maxio.GetFamilyProductsAsync(cancellationToken);
        var siteTask = maxio.GetSiteAsync(cancellationToken);
        await Task.WhenAll(productsTask, siteTask);

        var site = await siteTask;
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw MaxioException.InvalidResponse("read site currency");
        }

        var plans = (await productsTask).Where(product => product.CanSubscribe)
            .Select(product => ToPlan(product, site.Currency))
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Handle, StringComparer.Ordinal)
            .ToArray();
        return new SubscriptionPlansResponse(plans);
    }

    internal async Task<(SubscriptionDto? Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        // The same account and plan always produce the same reference. Maxio enforces its uniqueness.
        var planHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planHandle)));
        var subscriptionReference = $"eshop-subscription-{user.Id}-{planHash}";
        var existing = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (await ConfirmSignupAsync(existing, customerReference, subscriptionReference, cancellationToken), false);
        }

        var product = await maxio.FindProductAsync(planHandle, cancellationToken);
        if (product is not { CanSubscribe: true, ProductFamily.ArchivedAt: null }
            || !string.Equals(product.Handle, planHandle, StringComparison.Ordinal)
            || !string.Equals(product.ProductFamily.Handle, options.Value.ProductFamilyHandle, StringComparison.Ordinal))
        {
            return (null, false);
        }

        var site = await maxio.GetSiteAsync(cancellationToken);
        var customer = await GetOrCreateCustomerAsync(user, customerReference, cancellationToken);
        var request = new MaxioCreateSubscription(subscriptionReference, customer.Id, product.Handle,
            site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice");
        var created = await maxio.TryCreateSubscriptionAsync(request, cancellationToken);
        if (created is not null)
        {
            return (await ConfirmSignupAsync(created, customerReference, subscriptionReference, cancellationToken), true);
        }

        // A concurrent signup can win after the lookup. Recover its record after Maxio's 422 response.
        existing = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken)
            ?? throw MaxioException.Rejected("create the subscription");
        return (await ConfirmSignupAsync(existing, customerReference, subscriptionReference, cancellationToken), false);
    }

    internal async Task<MySubscriptionsResponse> ListSubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse([]);
        }

        ValidateCustomer(customer, customerReference);
        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return new MySubscriptionsResponse(subscriptions.Select(item =>
        {
            var subscription = item?.Subscription;
            if (subscription?.Customer?.Id != customer.Id)
            {
                throw MaxioException.InvalidResponse("list customer subscriptions");
            }

            return ToSubscription(subscription);
        }).ToArray());
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            // Identity stores an email and username, so use the account name for the required contact name.
            var name = user.UserName!.Split('@', 2)[0];
            customer = await maxio.TryCreateCustomerAsync(
                new MaxioCreateCustomer(reference, name, "Customer", user.Email!), cancellationToken)
                ?? await maxio.FindCustomerAsync(reference, cancellationToken)
                ?? throw MaxioException.Rejected("create the billing customer");
        }

        ValidateCustomer(customer, reference);
        return customer;
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-customer-{user.Id}";

    private static void ValidateCustomer(MaxioCustomer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference)
        {
            throw MaxioException.InvalidResponse("resolve billing customer");
        }
    }

    private static SubscriptionPlanDto ToPlan(MaxioProduct product, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || product.PriceInCents is not >= 0 || product.Interval is not > 0
            || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw MaxioException.InvalidResponse("read plan pricing");
        }

        return new SubscriptionPlanDto(product.Handle, product.Name, product.PriceInCents.Value, currency,
            product.Interval.Value, product.IntervalUnit);
    }

    private async Task<SubscriptionDto> ConfirmSignupAsync(MaxioSubscription subscription, string customerReference,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        var confirmation = ToOwnedSubscription(subscription, customerReference, subscriptionReference);
        // A retry can see the pending record while the original signup is still completing.
        using var confirmationWindow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        confirmationWindow.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            for (var delay = 125; confirmation.State == "pending" && delay <= 1000; delay *= 2)
            {
                await Task.Delay(delay, confirmationWindow.Token);
                var current = await maxio.FindSubscriptionAsync(subscriptionReference, confirmationWindow.Token);
                if (current is not null)
                {
                    confirmation = ToOwnedSubscription(current, customerReference, subscriptionReference);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The caller can retrieve the eventual state through the account endpoint.
        }

        return confirmation;
    }

    private static SubscriptionDto ToOwnedSubscription(MaxioSubscription subscription, string customerReference,
        string subscriptionReference)
    {
        if (subscription.Reference != subscriptionReference || subscription.Customer?.Reference != customerReference)
        {
            throw MaxioException.InvalidResponse("resolve subscription owner");
        }

        return ToSubscription(subscription);
    }

    private static SubscriptionDto ToSubscription(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw MaxioException.InvalidResponse("read subscription");
        }

        var nextBillingAt = subscription.CancelAtEndOfPeriod == true
            || subscription.State is "canceled" or "expired" or "failed_to_create" or "on_hold" or "suspended" or "trial_ended"
            ? null
            : subscription.CurrentPeriodEndsAt;
        return new SubscriptionDto(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State,
            nextBillingAt, subscription.PaymentCollectionMethod);
    }
}
