using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Caching.Memory;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioApiService
{
    private const string SiteCacheKey = "maxio:site";
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IMemoryCache _cache;

    public MaxioApiService(MaxioAdvancedBillingClient client, IMemoryCache cache)
    {
        _client = client;
        _cache = cache;
    }

    public MaxioAdvancedBillingClient Client => _client;

    public async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        return await call(cts.Token);
    }

    public async Task<List<Product>> ListPlansAsync(CancellationToken ct)
    {
        var products = new List<Product>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var responses = await CallAsync(
                token => _client.Products.ListProducts(
                    new ListProductsRequest
                    {
                        Page = page,
                        PerPage = PageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: token),
                ct);

            products.AddRange(responses.Select(response => response.Product));

            if (responses.Count < PageSize)
            {
                return products;
            }
        }

        throw new MaxioPaginationLimitException("The Maxio plan catalog is too large to list.");
    }

    public async Task<List<ProductFamily>> ListFamiliesAsync(CancellationToken ct)
    {
        var responses = await CallAsync(
            token => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: token),
            ct);

        return responses
            .Select(response => response.ProductFamily)
            .Where(family => family is not null)
            .Select(family => family!)
            .ToList();
    }

    public async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(SiteCacheKey, out Site? cached) && cached is not null)
        {
            return cached;
        }

        var response = await CallAsync(
            token => _client.Sites.ReadSite(cancellationToken: token),
            ct);

        _cache.Set(SiteCacheKey, response.Site, TimeSpan.FromMinutes(5));
        return response.Site;
    }

    public async Task<CollectionMethod> GetPaymentCollectionMethodAsync(CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        return site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;
    }

    public async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var responses = await CallAsync(
            token => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token),
            ct);

        return responses
            .Select(response => response.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => subscription!)
            .ToList();
    }

    public async Task<Subscription?> GetOwnedSubscriptionAsync(int customerId, int subscriptionId, CancellationToken ct)
    {
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, ct);
        return subscriptions.FirstOrDefault(subscription => subscription.Id == subscriptionId);
    }

    public async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await CallAsync(
            token => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: token),
            ct);

        return response.Subscription
            ?? throw new MaxioProviderException("Maxio did not return the subscription.", 502);
    }

    public async Task<Subscription?> TryReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return await ReadSubscriptionAsync(subscriptionId, ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Subscription> CreateSubscriptionAsync(
        int customerId,
        string planHandle,
        CollectionMethod paymentCollectionMethod,
        string reference,
        CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = paymentCollectionMethod,
                                Reference = reference
                            }
                        }
                    },
                    cancellationToken: token),
                ct);

            return response.Subscription
                ?? throw new MaxioProviderException("Maxio did not return the created subscription.", 502);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorListResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<Subscription> PauseSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.SubscriptionStatus.PauseSubscription(
                    new PauseSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: token),
                ct);

            return response.Subscription
                ?? throw new MaxioProviderException("Maxio did not return the paused subscription.", 502);
        }
        catch (ApiException<PauseSubscriptionError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorListResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<Subscription> ResumeSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: token),
                ct);

            return response.Subscription
                ?? throw new MaxioProviderException("Maxio did not return the resumed subscription.", 502);
        }
        catch (ApiException<ResumeSubscriptionError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorListResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<Subscription> CancelSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: token),
                ct);

            return response.Subscription
                ?? await ReadSubscriptionAsync(subscriptionId, ct);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onCancelSubscriptionErrorResponse: error => MaxioResults.Messages(error),
                    onNoContent: raw => MaxioResults.RawMessage(raw),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<Subscription> ReactivateSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.SubscriptionStatus.ReactivateSubscription(
                    new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = false }
                    },
                    cancellationToken: token),
                ct);

            return response.Subscription
                ?? throw new MaxioProviderException("Maxio did not return the reactivated subscription.", 502);
        }
        catch (ApiException<ReactivateSubscriptionError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorListResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<Subscription> UpdateSubscriptionAsync(
        int subscriptionId,
        UpdateSubscription update,
        CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest { Subscription = update }
                    },
                    cancellationToken: token),
                ct);

            return response.Subscription
                ?? await ReadSubscriptionAsync(subscriptionId, ct);
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorListResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<Product> ReadProductAsync(int productId, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.Products.ReadProduct(
                    new ReadProductRequest { ProductId = productId },
                    cancellationToken: token),
                ct);

            return response.Product;
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioProviderException(MaxioResults.RawMessage(ex.Error), (int)ex.StatusCode, ex);
        }
    }

    public async Task<ProductPricePoint> ReadProductPricePointAsync(
        int productId,
        int pricePointId,
        CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.ProductPricePoints.ReadProductPricePoint(
                    new ReadProductPricePointRequest
                    {
                        ProductId = productId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true
                    },
                    cancellationToken: token),
                ct);

            return response.PricePoint;
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioProviderException(MaxioResults.RawMessage(ex.Error), (int)ex.StatusCode, ex);
        }
    }

    public async Task<Product> CreateProductAsync(
        string productFamilyId,
        CreateOrUpdateProduct product,
        CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.Products.CreateProduct(
                    new CreateProductRequest
                    {
                        ProductFamilyId = productFamilyId,
                        Body = new CreateOrUpdateProductRequest { Product = product }
                    },
                    cancellationToken: token),
                ct);

            return response.Product;
        }
        catch (ApiException<CreateProductError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorListResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<ProductFamily> CreateProductFamilyAsync(string name, string handle, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = name, Handle = handle }
                        }
                    },
                    cancellationToken: token),
                ct);

            return response.ProductFamily
                ?? throw new MaxioProviderException("Maxio did not return the product family.", 502);
        }
        catch (ApiException<CreateProductFamilyError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorListResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<CurrencyPricesResponse> CreateProductCurrencyPricesAsync(
        int productPricePointId,
        IReadOnlyList<CreateProductCurrencyPrice> prices,
        CancellationToken ct)
    {
        try
        {
            return await CallAsync(
                token => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = productPricePointId,
                        Body = new CreateProductCurrencyPricesRequest { CurrencyPrices = prices }
                    },
                    cancellationToken: token),
                ct);
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorArrayMapResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }

    public async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle },
                    cancellationToken: token),
                ct);

            return response.Product;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
    public async Task<CurrencyPricesResponse> UpdateProductCurrencyPricesAsync(
        int productPricePointId,
        IReadOnlyList<UpdateCurrencyPrice> prices,
        CancellationToken ct)
    {
        try
        {
            return await CallAsync(
                token => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = productPricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = prices }
                    },
                    cancellationToken: token),
                ct);
        }
        catch (ApiException<UpdateProductCurrencyPricesError> ex)
        {
            throw new MaxioProviderException(
                ex.Error.Match(
                    onErrorArrayMapResponseModel: error => MaxioResults.Messages(error),
                    otherwise: raw => MaxioResults.RawMessage(raw)),
                (int)ex.StatusCode,
                ex);
        }
    }
    public async Task<Subscription?> TryFindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await CallAsync(
                token => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token),
                ct);

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
