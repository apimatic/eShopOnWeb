using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionBilling(MaxioClient maxio, IOptions<MaxioOptions> options)
{
    internal async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await maxio.ReadSiteAsync(cancellationToken);
        var currency = RequireText(site.Currency);
        var plans = new List<SubscriptionPlan>();

        await foreach (var product in AvailableProductsAsync(cancellationToken))
        {
            plans.Add(new SubscriptionPlan(product.Handle!, RequireText(product.Name), product.Description,
                product.PriceInCents, currency, product.Interval, RequireText(product.IntervalUnit)));
        }

        return plans;
    }

    internal async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var reference = "eshop-sub-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{customerReference}:{planHandle}")));

        // A replay can still return the original enrollment after its plan leaves the catalog.
        var existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return (ReadEnrollment(existing, customerReference, reference), false);
        }

        await CheckPlanAsync(planHandle, cancellationToken);
        var site = await maxio.ReadSiteAsync(cancellationToken);
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var request = new MaxioCreateSubscription(customer.Id, planHandle, reference,
            site.RelationshipInvoicingEnabled ? "remittance" : "invoice");

        try
        {
            var subscription = await maxio.CreateSubscriptionAsync(request, cancellationToken);
            return (ReadEnrollment(subscription, customerReference, reference), true);
        }
        catch (MaxioException ex) when (ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            // Both requests can reach POST before either lookup sees an enrollment. On a
            // reference conflict, return the winner. Other validation failures remain errors.
            var subscription = await maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (subscription is null)
            {
                throw;
            }

            return (ReadEnrollment(subscription, customerReference, reference), false);
        }
    }

    internal async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(
        ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        CheckCustomer(customer, reference);
        var responses = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var subscriptions = new List<SubscriptionDetails>(responses.Length);
        foreach (var response in responses)
        {
            var subscription = response?.Subscription;
            if (subscription?.Customer?.Id != customer.Id)
            {
                throw MaxioClient.InvalidResponse();
            }

            subscriptions.Add(ToDetails(subscription));
        }

        return subscriptions;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return CheckCustomer(customer, reference);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "An account email is required to subscribe.");
        }

        try
        {
            // ApplicationUser has no name fields. Maxio requires both name fields and an email.
            customer = await maxio.CreateCustomerAsync(new("eShop", "Shopper", user.Email, reference), cancellationToken);
        }
        catch (MaxioException ex) when (ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            customer = await maxio.FindCustomerAsync(reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }
        }

        return CheckCustomer(customer, reference);
    }

    private async Task CheckPlanAsync(string handle, CancellationToken cancellationToken)
    {
        await foreach (var product in AvailableProductsAsync(cancellationToken))
        {
            if (string.Equals(product.Handle, handle, StringComparison.Ordinal))
            {
                return;
            }
        }

        throw new MaxioException(StatusCodes.Status404NotFound, "That subscription plan is unavailable.");
    }

    private async IAsyncEnumerable<MaxioProduct> AvailableProductsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var familyHandle = options.Value.ProductFamilyHandle!;
        for (var page = 1; ; page++)
        {
            var products = await maxio.ListProductsAsync(familyHandle, page, pageSize, cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw MaxioClient.InvalidResponse();
                if (!string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null &&
                    !product.RequireCreditCard && !product.RequireShippingAddress)
                {
                    yield return product;
                }
            }

            if (products.Length < pageSize)
            {
                yield break;
            }
        }
    }

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static MaxioCustomer CheckCustomer(MaxioCustomer? customer, string reference) =>
        customer is not null && customer.Id > 0 && customer.Reference == reference
            ? customer
            : throw MaxioClient.InvalidResponse();

    private static SubscriptionDetails ReadEnrollment(MaxioSubscription subscription, string customerReference, string reference)
    {
        CheckCustomer(subscription.Customer, customerReference);
        if (subscription.Reference != reference)
        {
            throw MaxioClient.InvalidResponse();
        }

        return ToDetails(subscription);
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription) => new(
        subscription.Id > 0 ? subscription.Id : throw MaxioClient.InvalidResponse(),
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        RequireText(subscription.Currency),
        RequireText(subscription.State),
        subscription.NextAssessmentAt);

    private static string RequireText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? throw MaxioClient.InvalidResponse() : value;
}
