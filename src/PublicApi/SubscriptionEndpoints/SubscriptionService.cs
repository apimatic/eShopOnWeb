using System;
using System.Collections.Generic;
using System.IO;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionService(
    MaxioAdvancedBillingClient client, BillingSettings settings, BillingClaims claims)
{
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; page <= 20; page++)
        {
            var results = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = pageSize,
                    IncludeArchived = false
                }, cancellationToken: ct);

            foreach (var result in results)
            {
                var product = result?.Product ?? throw new InvalidDataException();
                if (string.IsNullOrWhiteSpace(product.ProductFamily?.Handle))
                    throw new InvalidDataException();
                if (product.ArchivedAt == null && product.RequireCreditCard != true &&
                    !string.IsNullOrWhiteSpace(product.Handle) &&
                    product.ProductFamily.Handle == settings.ProductFamilyHandle)
                {
                    plans.Add(ToPlan(product));
                }
            }

            if (results.Count < pageSize)
                return new(plans, false);
        }
        return new(plans, true);
    }

    public async Task<SubscribeResponse> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var catalog = await ListPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan == null)
        {
            if (catalog.IsTruncated)
                throw new BillingProblem(503, "The plan catalog is incomplete.");
            throw new BillingProblem(400, "Choose a productHandle from the available plans.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingProblem(422, "Your account needs an email address.");

        var account = CustomerReference(user.Id);
        var (customer, _) = await claims.EnsureAsync(account,
            () => LookupCustomerAsync(account, ct),
            () => CreateCustomerAsync(account, user.Email, ct),
            c => c.Id!.Value, ct);
        var customerId = customer.Id!.Value;

        var reference = Reference(account + "/" + settings.ProductFamilyHandle + "/" + plan.Handle);
        var (subscription, created) = await claims.EnsureAsync(reference,
            async () => (await ListSubscriptionsAsync(customerId, account, ct))
                .FirstOrDefault(s => s.Plan.Handle == plan.Handle),
            () => CreateSubscriptionAsync(customerId, account, plan.Handle, reference, ct),
            s => s.Id, ct);
        return new(subscription, created);
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var customer = await LookupCustomerAsync(reference, ct);
        return new(customer != null ? await ListSubscriptionsAsync(customer.Id!.Value, reference, ct) : []);
    }

    private async Task<Customer?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return ValidateCustomer(response, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper"
                }
            }
        }, WriteOnce, ct);
        return ValidateCustomer(result, reference);
    }

    private async Task<List<SubscriptionDetails>> ListSubscriptionsAsync(int customerId, string account, CancellationToken ct)
    {
        var results = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        var items = new List<SubscriptionDetails>();
        foreach (var result in results)
        {
            var item = result?.Subscription ?? throw new InvalidDataException();
            // Component-only subscriptions have no product. A missing family on a
            // product, however, cannot safely establish absence before a write.
            if (item.Product == null)
                continue;
            if (string.IsNullOrWhiteSpace(item.Product.ProductFamily?.Handle))
                throw new InvalidDataException();
            if (item.Product.ProductFamily.Handle == settings.ProductFamilyHandle)
                items.Add(ToDetails(item, customerId, account));
        }
        return items;
    }

    private async Task<SubscriptionDetails> CreateSubscriptionAsync(
        int customerId, string account, string handle, string reference, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = handle,
                    CustomerId = customerId,
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOnce, ct);

        var item = response.Subscription;
        if (item?.Reference != reference || item.Product?.Handle != handle ||
            item.Product.ProductFamily?.Handle != settings.ProductFamilyHandle)
            throw new InvalidDataException();

        return ToDetails(item, customerId, account);
    }

    private static string CustomerReference(string userId) => Reference("eshop/user/" + userId);

    private static string Reference(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Customer ValidateCustomer(CustomerResponse result, string reference) =>
        result.Customer.Reference == reference && result.Customer.Id is > 0
            ? result.Customer : throw new InvalidDataException();

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is null or < 0 || product.Interval is null or <= 0 || product.IntervalUnit == null)
            throw new InvalidDataException();
        return new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value);
    }

    private static SubscriptionDetails ToDetails(Subscription item, int customerId, string account)
    {
        if (item.Customer?.Id != customerId || item.Customer.Reference != account || item.Id is null or <= 0 ||
            item.State == null || item.Product == null)
            throw new InvalidDataException();

        return new(item.Id.Value, ToPlan(item.Product), item.State.Value, item.NextAssessmentAt, item.Currency);
    }
}
