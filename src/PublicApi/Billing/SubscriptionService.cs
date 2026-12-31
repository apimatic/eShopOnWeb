using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;

    internal SubscriptionService(MaxioClient maxio)
    {
        _maxio = maxio;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var site = await _maxio.GetSiteAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw BillingException.InvalidResponse();
        }

        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await _maxio.ListProductsAsync(page, pageSize, cancellationToken);
            plans.AddRange(products.Select(entry => entry.Product).Where(IsAvailable).Select(product =>
                new SubscriptionPlan(product.Handle, product.Name, product.Description, product.PriceInCents,
                    site.Currency, product.Interval, product.IntervalUnit)));
            if (products.Length < pageSize)
            {
                return plans;
            }
        }
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = GetCustomerReference(user);
        // Maxio enforces reference uniqueness on both resources. Stable references also make
        // a retry safe when a create succeeded upstream but its response was lost.
        var referenceBytes = Encoding.UTF8.GetBytes($"{customerReference}\n{planHandle}");
        var subscriptionReference = $"eshop-sub-{Convert.ToHexString(SHA256.HashData(referenceBytes))}";
        var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (await ConfirmSubscriptionAsync(existing, customerReference, subscriptionReference, cancellationToken), false);
        }

        var product = await _maxio.FindProductAsync(planHandle, cancellationToken);
        if (product is null || !string.Equals(product.Handle, planHandle, StringComparison.Ordinal) || !IsAvailable(product))
        {
            throw new BillingException(StatusCodes.Status404NotFound, "The subscription plan is unavailable.");
        }

        var site = await _maxio.GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw BillingException.InvalidResponse()
        };
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var request = new MaxioCreateSubscription(customer.Id, product.Handle, subscriptionReference,
            collectionMethod, site.Test ? "false" : null);

        try
        {
            var created = await _maxio.CreateSubscriptionAsync(request, cancellationToken);
            return (await ConfirmSubscriptionAsync(created, customerReference, subscriptionReference, cancellationToken), true);
        }
        catch (BillingException ex) when (ex.CanReconcileWrite)
        {
            var recovered = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (recovered is not null)
            {
                return (await ConfirmSubscriptionAsync(recovered, customerReference, subscriptionReference, cancellationToken), false);
            }

            if (ex.MaxioStatus == HttpStatusCode.UnprocessableEntity)
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                    "The billing provider could not enroll this account in the selected plan.", ex.MaxioStatus);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var reference = GetCustomerReference(user);
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        ConfirmCustomer(customer, reference);
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(entry => entry.Subscription)
            .Where(subscription => subscription.Customer?.Id == customer.Id
                && subscription.Product?.ProductFamily?.Handle == _maxio.ProductFamilyHandle)
            .Select(ToDetails)
            .ToArray();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "The account needs an email address to subscribe.");
            }

            try
            {
                // Identity stores an email address but has no fields for a shopper's name.
                customer = await _maxio.CreateCustomerAsync(new MaxioCreateCustomer("eShop", "Shopper", user.Email, reference),
                    cancellationToken);
            }
            catch (BillingException ex) when (ex.CanReconcileWrite)
            {
                customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
                if (customer is null)
                {
                    throw;
                }
            }
        }

        ConfirmCustomer(customer, reference);
        return customer;
    }

    private bool IsAvailable(MaxioProduct product) => product.ProductFamily?.Handle == _maxio.ProductFamilyHandle
        && product.ArchivedAt is null && product.RequireCreditCard == false;

    private static string GetCustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    private static void ConfirmCustomer(MaxioCustomer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference)
        {
            throw BillingException.InvalidResponse();
        }
    }

    private async Task<SubscriptionDetails> ConfirmSubscriptionAsync(MaxioSubscription subscription, string customerReference,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        // A concurrent lookup can see the subscription before Maxio finishes processing signup.
        for (var attempt = 0; attempt < 3 && subscription.State == "pending"; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            subscription = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken)
                ?? throw BillingException.InvalidResponse();
        }

        if (subscription.State == "failed_to_create")
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                "The billing provider could not enroll this account in the selected plan.");
        }

        return ConfirmSubscription(subscription, customerReference, subscriptionReference);
    }

    private static SubscriptionDetails ConfirmSubscription(MaxioSubscription subscription, string customerReference,
        string subscriptionReference)
    {
        if (subscription.Customer?.Reference != customerReference || subscription.Reference != subscriptionReference)
        {
            throw BillingException.InvalidResponse();
        }

        return ToDetails(subscription);
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        if (subscription.Id <= 0 || product is null || string.IsNullOrWhiteSpace(product.Handle)
            || string.IsNullOrWhiteSpace(product.Name) || subscription.ProductPriceInCents is null
            || string.IsNullOrWhiteSpace(subscription.Currency) || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw BillingException.InvalidResponse();
        }

        return new SubscriptionDetails(subscription.Id, product.Handle, product.Name, subscription.ProductPriceInCents.Value,
            subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }
}
