using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionService(MaxioAdvancedBillingClient client, BillingWrites writes,
    IOptions<MaxioSettings> settings)
{
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };
    private readonly string _family = settings.Value.ProductFamilyHandle;

    public async Task<SubscriptionPlansResponse> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= 25; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_family}",
                    Page = page,
                    PerPage = pageSize,
                    IncludeArchived = false
                }, cancellationToken: ct) ?? throw new InvalidBillingResponseException();

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponseException();
                if (product.ArchivedAt == null && product.RequireCreditCard != true &&
                    !string.IsNullOrWhiteSpace(product.Handle) &&
                    (product.ProductFamily?.Handle == null || product.ProductFamily.Handle == _family))
                    plans.Add(ToPlan(product));
            }

            if (products.Count < pageSize)
                return new(plans, false);
        }
        return new(plans, true);
    }

    public async Task<MySubscriptionsResponse> MineAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), ct);
        if (customer == null)
            return new([]);

        var subscriptions = await ListAsync(customer.Id!.Value, ct);
        return new(subscriptions.Select(ToDetails).ToList());
    }

    public async Task<SubscriptionDetails?> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var catalog = await PlansAsync(ct);
        if (!catalog.Plans.Any(p => p.Handle == handle))
        {
            if (catalog.IsTruncated)
                throw new InvalidBillingResponseException();
            return null;
        }

        var reference = CustomerReference(user.Id);
        var customer = await writes.EnsureAsync(reference,
            token => FindCustomerAsync(reference, token),
            token => CreateCustomerAsync(reference, user.Email!, token),
            c => c.Id!.Value, ct);

        var customerId = customer.Id!.Value;
        var subscriptionReference = "eshop-plan-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}\n{handle}")));
        return await writes.EnsureAsync(subscriptionReference,
            async token =>
            {
                var items = await ListAsync(customerId, token);
                var match = items.FirstOrDefault(s => s.Reference == subscriptionReference || s.Product?.Handle == handle);
                return match == null ? null : ToDetails(match);
            },
            token => CreateSubscriptionAsync(customerId, handle, subscriptionReference, token),
            s => s.Id, ct);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return VerifyCustomer(response?.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper"
                }
            }
        }, NoRetries, ct);
        return VerifyCustomer(response?.Customer, reference);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new InvalidBillingResponseException();

    private async Task<List<Subscription>> ListAsync(int customerId, CancellationToken ct)
    {
        var items = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)
            ?? throw new InvalidBillingResponseException();
        var result = new List<Subscription>();
        foreach (var item in items)
        {
            var subscription = VerifyOwner(item?.Subscription, customerId);
            // Component-only subscriptions have no plan.
            if (subscription.Product != null &&
                (subscription.Product.ProductFamily?.Handle == null || subscription.Product.ProductFamily.Handle == _family))
                result.Add(subscription);
        }
        return result;
    }

    private async Task<SubscriptionDetails> CreateSubscriptionAsync(int customerId, string handle,
        string reference, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = handle,
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, NoRetries, ct);
        var subscription = VerifyOwner(response?.Subscription, customerId);
        if (subscription.Product?.Handle != handle)
            throw new InvalidBillingResponseException();
        return ToDetails(subscription);
    }

    private static Subscription VerifyOwner(Subscription? subscription, int customerId) =>
        subscription is { Id: > 0 } && (subscription.Customer?.Id == null || subscription.Customer.Id == customerId)
            ? subscription : throw new InvalidBillingResponseException();

    private static SubscriptionPlan ToPlan(Product product) =>
        product is { Handle: { Length: > 0 }, Name: { Length: > 0 }, PriceInCents: >= 0,
            Interval: > 0, IntervalUnit: not null }
            ? new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value)
            : throw new InvalidBillingResponseException();

    private static SubscriptionDetails ToDetails(Subscription subscription) =>
        subscription is { Product: not null, Id: > 0, State: not null }
            ? new(subscription.Id.Value, ToPlan(subscription.Product), subscription.Currency,
                subscription.State.Value, subscription.NextAssessmentAt)
            : throw new InvalidBillingResponseException();
}
