using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record BillingCustomer(int Id);

public sealed class MaxioBilling(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options,
    ILogger<MaxioBilling> logger)
{
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };
    private readonly string _family = options.Value.ProductFamilyHandle;

    public async Task<PlansResponse> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var result = new PlansResponse();
        for (int page = 1; page <= 25; page++)
        {
            var batch = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _family,
                    Page = page,
                    PerPage = pageSize,
                    IncludeArchived = false
                }, cancellationToken: ct);

            foreach (var item in batch)
            {
                var product = item.Product;
                if (product.ArchivedAt == null && product.ProductFamily?.ArchivedAt == null &&
                    product.RequireCreditCard != true && !string.IsNullOrWhiteSpace(product.Handle) &&
                    (product.ProductFamily?.Handle == null || product.ProductFamily.Handle == _family))
                {
                    result.Plans.Add(Plan(product));
                }
            }

            if (batch.Count < pageSize)
                return result;
        }

        logger.LogWarning("Maxio product page limit reached");
        result.IsTruncated = true;
        return result;
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return CustomerId(response.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.Error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShop",
                    LastName = "Shopper",
                    Email = email,
                    Reference = reference
                }
            }
        }, WriteOnce, ct);
        return CustomerId(response.Customer, reference);
    }

    public async Task<List<SubscriptionDetails>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var responses = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);

        var subscriptions = new List<SubscriptionDetails>();
        foreach (var response in responses)
        {
            var subscription = response.Subscription ?? throw new InvalidDataException();
            // A component-only subscription has no plan.
            if (subscription.Product != null)
                subscriptions.Add(Details(subscription, customerId));
        }
        return subscriptions;
    }

    public async Task<SubscriptionDetails?> FindEnrollmentAsync(int customerId, string handle, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var match = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Plan.Handle == handle);
            if (match?.State != SubscriptionState.Pending.Value)
                return match;

            // Pending can disappear entirely if signup fails.
            await Task.Delay(250, ct);
        }
        throw new BillingPendingException();
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(int customerId, string handle,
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
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    Reference = reference
                }
            }
        }, WriteOnce, ct);

        var subscription = response.Subscription ?? throw new InvalidDataException();
        if (subscription.Product?.Handle != handle ||
            subscription.Reference != null && subscription.Reference != reference)
            throw new InvalidDataException();

        if (subscription.State == SubscriptionState.Pending)
            return await FindEnrollmentAsync(customerId, handle, ct) ?? throw new BillingPendingException();
        return Details(subscription, customerId);
    }

    private static BillingCustomer CustomerId(Customer customer, string reference) =>
        customer.Id is > 0 && customer.Reference == reference
            ? new BillingCustomer(customer.Id.Value) : throw new InvalidDataException();

    private static SubscriptionPlan Plan(Product product, long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.Interval is not > 0 || product.IntervalUnit == null)
            throw new InvalidDataException();

        return new SubscriptionPlan(product.Handle, product.Name,
            subscribedPrice ?? product.PriceInCents ?? throw new InvalidDataException(),
            product.Interval.Value, product.IntervalUnit.Value);
    }

    private static SubscriptionDetails Details(Subscription subscription, int customerId)
    {
        if (subscription.Id is not > 0 || subscription.State == null || subscription.Product == null ||
            subscription.Customer?.Id is int owner && owner != customerId)
            throw new InvalidDataException();

        return new SubscriptionDetails(subscription.Id.Value, Plan(subscription.Product, subscription.ProductPriceInCents),
            subscription.Currency, subscription.State.Value, subscription.NextAssessmentAt);
    }
}
