using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBilling(MaxioClient maxio)
{
    private static readonly int[] LookupDelaysMs = [100, 250, 500, 1000, 2000];

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var site = await maxio.ReadSiteAsync(cancellationToken);
        return products.Where(IsAvailable).Select(product => new SubscriptionPlanDto(product.Handle!, product.Name,
            product.Description, product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customerReference = ReferenceFor("customer", userId);
        var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return [];
        }

        VerifyCustomer(customer, customerReference);
        var entries = await maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return entries.Select(entry =>
        {
            var subscription = entry.Subscription;
            VerifyCustomer(subscription.Customer, customerReference, customer.Id);
            return ToSubscriptionDto(subscription);
        }).ToArray();
    }

    public async Task<(SubscriptionDto? Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string planHandle, SubscribeRequest request, CancellationToken cancellationToken)
    {
        var customerReference = ReferenceFor("customer", user.Id);
        var subscriptionReference = ReferenceFor("subscription", customerReference, planHandle);

        // The reference outlives Maxio's 60-minute duplicate-prevention window.
        var subscription = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (subscription is not null)
        {
            return (VerifySubscription(subscription, subscriptionReference, customerReference), false);
        }

        var products = await maxio.ListProductsAsync(cancellationToken);
        if (!products.Any(product => product.Handle == planHandle && IsAvailable(product)))
        {
            return (null, false);
        }

        var site = await maxio.ReadSiteAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var customer = await GetOrCreateCustomerAsync(user, customerReference, request, cancellationToken);
        try
        {
            subscription = await maxio.CreateSubscriptionAsync(customer.Id, planHandle, subscriptionReference,
                paymentCollectionMethod, cancellationToken);
            return (VerifySubscription(subscription, subscriptionReference, customerReference, customer.Id), true);
        }
        catch (MaxioException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            subscription = await WaitForRecordAsync(
                () => maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken),
                "confirm subscription", cancellationToken);
            return (VerifySubscription(subscription, subscriptionReference, customerReference, customer.Id), false);
        }
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, string reference,
        SubscribeRequest request, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            try
            {
                customer = await maxio.CreateCustomerAsync(reference, user.Email!,
                    request.FirstName?.Trim() ?? "eShopOnWeb", request.LastName?.Trim() ?? "Shopper", cancellationToken);
            }
            catch (MaxioException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
            {
                customer = await WaitForRecordAsync(() => maxio.FindCustomerAsync(reference, cancellationToken),
                    "confirm customer", cancellationToken);
            }
            catch (MaxioException exception) when (exception.WriteRejected)
            {
                // Maxio enforces a unique customer reference even if another client creates the customer.
                customer = await maxio.FindCustomerAsync(reference, cancellationToken);
                if (customer is null)
                {
                    throw;
                }
            }
        }

        VerifyCustomer(customer, reference);
        return customer;
    }

    private bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null && !product.RequireCreditCard &&
        product.ProductFamily is { ArchivedAt: null } family && family.Handle == maxio.ProductFamilyHandle;

    private static async Task<T> WaitForRecordAsync<T>(Func<Task<T?>> lookup, string operation,
        CancellationToken cancellationToken) where T : class
    {
        foreach (var delay in LookupDelaysMs)
        {
            await Task.Delay(delay, cancellationToken);
            var record = await lookup();
            if (record is not null)
            {
                return record;
            }
        }

        throw new MaxioException(operation, HttpStatusCode.ServiceUnavailable,
            retryAfter: new RetryConditionHeaderValue(TimeSpan.FromSeconds(2)));
    }

    private static string ReferenceFor(string resource, string account, string? plan = null)
    {
        var identity = Encoding.UTF8.GetBytes($"{resource}\n{account}\n{plan}");
        return $"eshop-{resource}-{Convert.ToHexString(SHA256.HashData(identity))}";
    }

    private static void VerifyCustomer(MaxioCustomer? customer, string reference, long? id = null)
    {
        if (customer is null || customer.Reference != reference || customer.Id <= 0 ||
            (id.HasValue && customer.Id != id.Value))
        {
            throw new MaxioException("verify customer ownership");
        }
    }

    private static SubscriptionDto VerifySubscription(MaxioSubscription subscription, string subscriptionReference,
        string customerReference, long? customerId = null)
    {
        VerifyCustomer(subscription.Customer, customerReference, customerId);
        if (subscription.Reference != subscriptionReference)
        {
            throw new MaxioException("verify subscription reference");
        }

        if (subscription.State == "failed_to_create")
        {
            throw new MaxioException("confirm subscription", HttpStatusCode.UnprocessableEntity, writeRejected: true);
        }

        return ToSubscriptionDto(subscription);
    }

    private static SubscriptionDto ToSubscriptionDto(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) ||
            string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw new MaxioException("read subscription details");
        }

        var product = subscription.Product;
        return new SubscriptionDto(subscription.Id, product?.Handle, product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, product?.Interval, product?.IntervalUnit,
            subscription.State, subscription.NextAssessmentAt);
    }
}
