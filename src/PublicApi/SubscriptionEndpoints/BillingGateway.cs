using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingGateway(BillingSdk sdk, MaxioSettings settings)
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public Task<SiteResponse> Site(CancellationToken ct) => sdk.Client.Sites.ReadSite(cancellationToken: ct);

    public async Task<PageResult<Product>> Products(CancellationToken ct, int startPage = 1)
    {
        var products = new List<Product>();
        for (var page = startPage; page < startPage + MaxPages; page++)
        {
            var result = await sdk.Client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + settings.ProductFamilyHandle, Page = page, PerPage = PageSize, IncludeArchived = false }, cancellationToken: ct);
            foreach (var item in result)
                if (item?.Product != null && item.Product.ArchivedAt == null && item.Product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(item.Product.Handle)) products.Add(item.Product);
            if (result.Count < PageSize) return new(products, false, null);
        }
        return new(products, true, startPage + MaxPages);
    }

    public async Task<PageResult<Subscription>> Subscriptions(int customerId, CancellationToken ct, int startPage = 1)
    {
        var subscriptions = new List<Subscription>();
        for (var page = startPage; page < startPage + MaxPages; page++)
        {
            var result = await sdk.Client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            foreach (var item in result)
            {
                // Never trust a server-side filter as an authorization boundary.
                if (item?.Subscription?.Customer?.Id == customerId) subscriptions.Add(item.Subscription);
            }
            if (result.Count < PageSize) return new(subscriptions, false, null);
        }
        return new(subscriptions, true, startPage + MaxPages);
    }

    public async Task<Customer?> CustomerByReference(string reference, CancellationToken ct)
    {
        try { return (await sdk.Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task<Subscription?> SubscriptionByReference(string reference, CancellationToken ct)
    {
        try { return (await sdk.Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task<Customer> CreateCustomer(string reference, string email, CancellationToken ct)
    {
        using var guard = sdk.BeginWrite();
        var result = await sdk.Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = "eShop", LastName = "Customer", Email = email, Reference = reference } }
        }, WriteOptions, cancellationToken: ct);
        return result.Customer;
    }

    public async Task<Subscription?> CreateSubscription(string customerReference, string productHandle, string reference, MaxioAdvancedBilling.Models.Enums.CollectionMethod collectionMethod, CancellationToken ct)
    {
        using var guard = sdk.BeginWrite();
        var result = await sdk.Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerReference = customerReference, ProductHandle = productHandle, Reference = reference, PaymentCollectionMethod = collectionMethod } }
        }, WriteOptions, cancellationToken: ct);
        return result.Subscription;
    }
}

public sealed record PageResult<T>(IReadOnlyList<T> Items, bool IsPartial, int? ContinuationPage);
