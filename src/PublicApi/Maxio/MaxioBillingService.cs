using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The single boundary in front of the Maxio Advanced Billing SDK.
/// Every provider failure becomes a <see cref="MaxioApiException"/> with a caller-safe reason.
/// </summary>
public sealed class MaxioBillingService
{
    private const int MaxPages = 50;
    private const int PageSize = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        IRepository<CatalogBrand> brands,
        Converge converge,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _converge = converge;
        _logger = logger;
    }

    public async Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken cancellationToken)
    {
        var (products, truncated) = await ListProductsInternalAsync(cancellationToken);
        return (products.Select(ToPlanDto).ToList(), truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string shopperKey,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var plan = await ResolvePlanAsync(planHandle, cancellationToken);
        var customerReference = CustomerReference(shopperKey);
        var subscriptionReference = $"{customerReference}:{plan.Handle}";

        var response = await _converge.OnceAsync(
            subscriptionReference,
            find: c => TryFindSubscriptionAsync(subscriptionReference, c),
            write: async c =>
            {
                var customer = await TryReadCustomerAsync(customerReference, c);
                var customerId = customer?.Customer.Id;
                var site = await ReadAsync(() => _client.Sites.ReadSite(cancellationToken: c));
                var collectionMethod = site.Site.RelationshipInvoicingEnabled == true
                    ? CollectionMethod.Remittance
                    : CollectionMethod.Invoice;

                var subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    PaymentCollectionMethod = collectionMethod,
                    Reference = subscriptionReference,
                    CustomerId = customerId
                };

                if (customerId is null)
                {
                    var (firstName, lastName) = SplitName(shopperKey);
                    subscription = subscription with
                    {
                        CustomerAttributes = new CustomerAttributes
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = shopperKey,
                            Reference = customerReference
                        }
                    };
                }

                try
                {
                    return await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest { Subscription = subscription }
                        },
                        cancellationToken: c);
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        hasList ? Join(list!.Errors) : null,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the subscription (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Subscribed shopper to plan {PlanHandle} (subscription {SubscriptionId}).",
            plan.Handle, response.Subscription?.Id);

        return ToSubscriptionDto(RequireSubscription(response.Subscription));
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(
        string shopperKey,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadOwnedSubscriptionAsync(shopperKey, subscriptionId, cancellationToken);
        return ToSubscriptionDto(subscription);
    }

    public async Task<SubscriptionDto> PauseAsync(
        string shopperKey,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        await EnsureOwnedAsync(shopperKey, subscriptionId, cancellationToken);

        var subscription = await _converge.OnceAsync(
            $"pause:{subscriptionId}",
            find: async c =>
            {
                var current = await TryReadSubscriptionByIdAsync(subscriptionId, c);
                return current?.State == SubscriptionState.OnHold ? current : null;
            },
            write: async c =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.PauseSubscription(
                        new PauseSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new PauseRequest()
                        },
                        cancellationToken: c);
                    return RequireSubscription(response.Subscription);
                }
                catch (ApiException<PauseSubscriptionError> ex)
                {
                    var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        hasList ? Join(list!.Errors) : null,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the pause (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Paused subscription {SubscriptionId}.", subscriptionId);
        return ToSubscriptionDto(subscription);
    }

    public async Task<SubscriptionDto> ResumeAsync(
        string shopperKey,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        await EnsureOwnedAsync(shopperKey, subscriptionId, cancellationToken);

        var subscription = await _converge.OnceAsync(
            $"resume:{subscriptionId}",
            find: async c =>
            {
                var current = await TryReadSubscriptionByIdAsync(subscriptionId, c);
                return current?.State is { } state
                       && state != SubscriptionState.OnHold
                       && state != SubscriptionState.Canceled
                       && state != SubscriptionState.Expired
                    ? current
                    : null;
            },
            write: async c =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: c);
                    return RequireSubscription(response.Subscription);
                }
                catch (ApiException<ResumeSubscriptionError> ex)
                {
                    var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        hasList ? Join(list!.Errors) : null,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the resume (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Resumed subscription {SubscriptionId}.", subscriptionId);
        return ToSubscriptionDto(subscription);
    }

    public async Task<SubscriptionDto> CancelAsync(
        string shopperKey,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        await EnsureOwnedAsync(shopperKey, subscriptionId, cancellationToken);

        var subscription = await _converge.OnceAsync(
            $"cancel:{subscriptionId}",
            find: async c =>
            {
                var current = await TryReadSubscriptionByIdAsync(subscriptionId, c);
                return current?.State == SubscriptionState.Canceled ? current : null;
            },
            write: async c =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest { Subscription = new CancellationOptions() }
                        },
                        cancellationToken: c);
                    return RequireSubscription(response.Subscription);
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    var preferred = (string?)null;
                    if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var errorResponse)
                        && errorResponse is not null)
                    {
                        if (errorResponse.TryGetErrorListResponse1(out var list))
                        {
                            preferred = Join(list.Errors);
                        }
                        else if (errorResponse.TryGetSingleErrorResponse1(out var single))
                        {
                            preferred = single.Error;
                        }
                    }

                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        preferred,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the cancellation (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Canceled subscription {SubscriptionId}.", subscriptionId);
        return ToSubscriptionDto(subscription);
    }

    public async Task<SubscriptionDto> RestartAsync(
        string shopperKey,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        await EnsureOwnedAsync(shopperKey, subscriptionId, cancellationToken);

        var subscription = await _converge.OnceAsync(
            $"restart:{subscriptionId}",
            find: async c =>
            {
                var current = await TryReadSubscriptionByIdAsync(subscriptionId, c);
                return current?.State is { } state
                       && (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
                    ? current
                    : null;
            },
            write: async c =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                        },
                        cancellationToken: c);
                    return RequireSubscription(response.Subscription);
                }
                catch (ApiException<ReactivateSubscriptionError> ex)
                {
                    var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        hasList ? Join(list!.Errors) : null,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the restart (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Restarted subscription {SubscriptionId}.", subscriptionId);
        return ToSubscriptionDto(subscription);
    }

    public async Task<SubscriptionDto> SwitchAsync(
        string shopperKey,
        int subscriptionId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        await EnsureOwnedAsync(shopperKey, subscriptionId, cancellationToken);
        var plan = await ResolvePlanAsync(planHandle, cancellationToken);

        var subscription = await _converge.OnceAsync(
            $"switch:{subscriptionId}:{plan.Handle}",
            find: async c =>
            {
                var current = await TryReadSubscriptionByIdAsync(subscriptionId, c);
                return string.Equals(current?.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                    ? current
                    : null;
            },
            write: async c =>
            {
                try
                {
                    var response = await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                            }
                        },
                        cancellationToken: c);
                    return RequireSubscription(response.Subscription);
                }
                catch (ApiException<UpdateSubscriptionError> ex)
                {
                    var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        hasList ? Join(list!.Errors) : null,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the plan switch (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Switched subscription {SubscriptionId} to plan {PlanHandle}.", subscriptionId, plan.Handle);
        return ToSubscriptionDto(subscription);
    }

    public async Task<UsageDayDto> GetUsageAsync(
        string shopperKey,
        int subscriptionId,
        DateOnly date,
        CancellationToken cancellationToken)
    {
        await EnsureOwnedAsync(shopperKey, subscriptionId, cancellationToken);

        var components = await ReadAsync(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
            cancellationToken: cancellationToken));

        var metered = components
            .Select(r => r.Component)
            .Where(c => c is not null
                        && c.ArchivedAt is null
                        && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new UsageDayDto { Date = date };

        foreach (var component in metered)
        {
            var componentId = component!.ComponentId ?? component.Id ?? 0;
            var entry = new UsageComponentDto { ComponentId = componentId, Name = component.Name };

            for (var page = 1; page <= MaxPages; page++)
            {
                var usages = await ReadAsync(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                        ComponentId = ComponentIdModel.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: cancellationToken));

                if (usages.Count == 0)
                {
                    break;
                }

                foreach (var usageResponse in usages)
                {
                    var usage = usageResponse.Usage;
                    var quantity = ReadQuantity(usage.Quantity);
                    if (quantity.HasValue)
                    {
                        entry.TotalQuantity += quantity.Value;
                    }

                    entry.Usages.Add(new UsageEntryDto
                    {
                        Id = usage.Id ?? 0,
                        Quantity = quantity,
                        CreatedAt = usage.CreatedAt
                    });
                }

                if (usages.Count < PageSize)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    result.Truncated = true;
                }
            }

            result.Components.Add(entry);
        }

        return result;
    }

    public async Task<PlanDto> CreatePlanAsync(
        int brandId,
        string name,
        decimal monthlyPrice,
        CancellationToken cancellationToken)
    {
        var brands = await _brands.ListAsync(cancellationToken);
        var brand = brands.FirstOrDefault(b => b.Id == brandId)
            ?? throw new MaxioApiException(400, $"Brand {brandId} is not in the shop catalog.");

        var familyHandle = $"eshop-brand-{brandId}";
        if (await FindFamilyAsync(familyHandle, cancellationToken) is null)
        {
            await _converge.OnceAsync(
                $"family:{familyHandle}",
                find: c => FindFamilyAsync(familyHandle, c),
                write: async c =>
                {
                    try
                    {
                        return await _client.ProductFamilies.CreateProductFamily(
                            new CreateProductFamilyOperationRequest
                            {
                                Body = new CreateProductFamilyRequest
                                {
                                    ProductFamily = new CreateProductFamily
                                    {
                                        Name = brand.Brand,
                                        Handle = familyHandle
                                    }
                                }
                            },
                            cancellationToken: c);
                    }
                    catch (ApiException<CreateProductFamilyError> ex)
                    {
                        var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                        var hasRaw = ex.Error.TryGetRawError(out var raw);
                        throw Typed(
                            (int)ex.StatusCode,
                            hasList ? Join(list!.Errors) : null,
                            hasRaw,
                            raw,
                            $"The billing provider rejected the product family (HTTP {(int)ex.StatusCode}).");
                    }
                    catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                    catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                    catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                    catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
                },
                cancellationToken);
        }

        var productHandle = $"eshop-{brandId}-{Slugify(name)}";
        var product = await _converge.OnceAsync(
            $"product:{productHandle}",
            find: c => TryReadProductByHandleAsync(productHandle, c),
            write: async c =>
            {
                try
                {
                    return await _client.Products.CreateProduct(
                        new CreateProductRequest
                        {
                            ProductFamilyId = $"handle:{familyHandle}",
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name,
                                    Description = name,
                                    PriceInCents = ToCents(monthlyPrice),
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                    Handle = productHandle,
                                    RequireCreditCard = false
                                }
                            }
                        },
                        cancellationToken: c);
                }
                catch (ApiException<CreateProductError> ex)
                {
                    var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        hasList ? Join(list!.Errors) : null,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the plan (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Created plan {PlanHandle} for brand {BrandId}.", productHandle, brandId);
        return ToPlanDto(product.Product);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(
        int planId,
        string currency,
        decimal price,
        CancellationToken cancellationToken)
    {
        var productResponse = await ReadAsync(() => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId },
            cancellationToken: cancellationToken));

        var pricePointId = productResponse.Product.DefaultProductPricePointId;
        if (pricePointId is null)
        {
            var defaultPoint = await FindDefaultPricePointAsync(planId, cancellationToken);
            pricePointId = defaultPoint?.Id;
        }

        if (pricePointId is not int resolvedPricePointId)
        {
            throw new MaxioApiException(422, $"Plan {planId} has no default price point to price.");
        }

        var site = await ReadAsync(() => _client.Sites.ReadSite(cancellationToken: cancellationToken));
        var siteCurrencies = new List<string>();
        if (!string.IsNullOrWhiteSpace(site.Site.Currency))
        {
            siteCurrencies.Add(site.Site.Currency);
        }

        if (site.Site.NonPrimaryCurrencies is not null)
        {
            siteCurrencies.AddRange(site.Site.NonPrimaryCurrencies);
        }

        var normalized = currency.Trim().ToUpperInvariant();
        if (!siteCurrencies.Any(c => string.Equals(c, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MaxioApiException(400, $"Currency '{currency}' is not defined for this site.");
        }

        await _converge.OnceAsync(
            $"currency:{resolvedPricePointId}:{normalized}",
            find: c => FindCurrencyPricesAsync(planId, resolvedPricePointId, normalized, c),
            write: async c =>
            {
                try
                {
                    return await _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = resolvedPricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = normalized,
                                        Price = ToMinorUnits(price),
                                        Role = CurrencyPriceRole.Baseline
                                    }
                                }
                            }
                        },
                        cancellationToken: c);
                }
                catch (ApiException<CreateProductCurrencyPricesError> ex)
                {
                    string? preferred = null;
                    if (ex.Error.TryGetErrorArrayMapResponse1(out var map)
                        && map?.Errors is { Count: > 0 } errors)
                    {
                        preferred = Join(errors.Select(kv => $"{kv.Key}: {kv.Value}"));
                    }

                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        preferred,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the currency price (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Priced plan {PlanId} price point {PricePointId} in {Currency}.",
            planId, resolvedPricePointId, normalized);

        return new CurrencyPriceDto
        {
            ProductPricePointId = resolvedPricePointId,
            Currency = normalized,
            Price = price
        };
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(
        int subscriptionId,
        DateOnly date,
        CancellationToken cancellationToken)
    {
        if (await TryReadSubscriptionByIdAsync(subscriptionId, cancellationToken) is null)
        {
            throw new MaxioApiException(404, $"Subscription {subscriptionId} was not found.");
        }

        var nextBillingAt = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var subscription = await _converge.OnceAsync(
            $"nextbilling:{subscriptionId}:{date:yyyy-MM-dd}",
            find: async c =>
            {
                var read = await TryReadSubscriptionByIdAsync(subscriptionId, c);
                return read?.CurrentPeriodEndsAt is { } ends
                       && ends.Date == date.ToDateTime(TimeOnly.MinValue)
                    ? read
                    : null;
            },
            write: async c =>
            {
                try
                {
                    var response = await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { NextBillingAt = nextBillingAt }
                            }
                        },
                        cancellationToken: c);
                    return RequireSubscription(response.Subscription);
                }
                catch (ApiException<UpdateSubscriptionError> ex)
                {
                    var hasList = ex.Error.TryGetErrorListResponse1(out var list);
                    var hasRaw = ex.Error.TryGetRawError(out var raw);
                    throw Typed(
                        (int)ex.StatusCode,
                        hasList ? Join(list!.Errors) : null,
                        hasRaw,
                        raw,
                        $"The billing provider rejected the next billing date (HTTP {(int)ex.StatusCode}).");
                }
                catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
                catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
                catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
                catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
            },
            cancellationToken);

        _logger.LogInformation("Set next billing date for subscription {SubscriptionId} to {Date}.",
            subscriptionId, date);

        return ToSubscriptionDto(subscription);
    }

    private async Task<(List<Product> Products, bool Truncated)> ListProductsInternalAsync(
        CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var pageItems = await ReadAsync(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: cancellationToken));

            if (pageItems.Count == 0)
            {
                break;
            }

            foreach (var item in pageItems)
            {
                if (item.Product is { ArchivedAt: null } product)
                {
                    products.Add(product);
                }
            }

            if (pageItems.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
            }
        }

        return (products, truncated);
    }

    private async Task<Product> ResolvePlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var (products, _) = await ListProductsInternalAsync(cancellationToken);
        var match = products.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        return match ?? throw new MaxioApiException(400, $"Plan '{planHandle}' is not available.");
    }

    private async Task EnsureOwnedAsync(string shopperKey, int subscriptionId, CancellationToken cancellationToken)
    {
        var customer = await TryReadCustomerAsync(CustomerReference(shopperKey), cancellationToken);
        if (customer?.Customer.Id is not int customerId)
        {
            throw new MaxioApiException(404, $"Subscription {subscriptionId} was not found.");
        }

        var subscriptions = await ReadAsync(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken));

        var owned = subscriptions.Any(r => r.Subscription?.Id == subscriptionId);
        if (!owned)
        {
            throw new MaxioApiException(404, $"Subscription {subscriptionId} was not found.");
        }
    }

    private async Task<Subscription> ReadOwnedSubscriptionAsync(
        string shopperKey,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        await EnsureOwnedAsync(shopperKey, subscriptionId, cancellationToken);
        var response = await ReadAsync(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: cancellationToken));

        return RequireSubscription(response.Subscription);
    }

    private async Task<SubscriptionResponse?> TryFindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            var hasRaw = ex.Error.TryGetRawError(out var raw);
            throw Typed(
                (int)ex.StatusCode,
                null,
                hasRaw,
                raw,
                $"The billing provider rejected the subscription lookup (HTTP {(int)ex.StatusCode}).");
        }
        catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
        catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
        catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
        catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
    }

    private async Task<Subscription?> TryReadSubscriptionByIdAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex) { throw TranslateRaw(ex); }
        catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
        catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
        catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
        catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
    }

    private async Task<CustomerResponse?> TryReadCustomerAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex) { throw TranslateRaw(ex); }
        catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
        catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
        catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
        catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
    }

    private async Task<ProductResponse?> TryReadProductByHandleAsync(
        string handle,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex) { throw TranslateRaw(ex); }
        catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
        catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
        catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
        catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
    }

    private async Task<ProductFamilyResponse?> FindFamilyAsync(
        string handle,
        CancellationToken cancellationToken)
    {
        var families = await ReadAsync(() => _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(),
            cancellationToken: cancellationToken));

        return families.FirstOrDefault(f =>
            string.Equals(f.ProductFamily?.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<ProductPricePoint?> FindDefaultPricePointAsync(
        int productId,
        CancellationToken cancellationToken)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await ReadAsync(() => _client.ProductPricePoints.ListProductPricePoints(
                new ListProductPricePointsRequest
                {
                    ProductId = ProductIdModel.Int(productId),
                    Page = page,
                    PerPage = PageSize
                },
                cancellationToken: cancellationToken));

            var match = response.PricePoints.FirstOrDefault(p => p.Type == PricePointType.Default);
            if (match is not null)
            {
                return match;
            }

            if (response.PricePoints.Count < PageSize)
            {
                break;
            }
        }

        return null;
    }

    private async Task<CurrencyPricesResponse?> FindCurrencyPricesAsync(
        int productId,
        int pricePointId,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(productId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                },
                cancellationToken: cancellationToken);

            var prices = response.PricePoint.CurrencyPrices;
            if (prices is null)
            {
                return null;
            }

            return prices.Any(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase))
                ? new CurrencyPricesResponse { CurrencyPrices = prices }
                : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex) { throw TranslateRaw(ex); }
        catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
        catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
        catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
        catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
    }

    private static async Task<T> ReadAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex) { throw TranslateRaw(ex); }
        catch (ResponseDeserializationException ex) { throw TranslateDeser(ex); }
        catch (SdkTimeoutException ex) { throw TranslateTimeout(ex); }
        catch (SdkConnectionException ex) { throw TranslateConnection(ex); }
        catch (AuthSchemeException ex) { throw TranslateAuth(ex); }
    }

    private static Subscription RequireSubscription(Subscription? subscription) =>
        subscription ?? throw new MaxioApiException(502, "The billing provider returned no subscription.");

    private static MaxioApiException Typed(
        int statusCode,
        string? preferred,
        bool hasRaw,
        RawError? raw,
        string fallback)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            return new MaxioApiException(statusCode, preferred);
        }

        if (hasRaw && raw is not null)
        {
            var body = DescribeBody(raw.ReadAsString());
            if (!string.IsNullOrWhiteSpace(body))
            {
                return new MaxioApiException(statusCode, body);
            }
        }

        return new MaxioApiException(statusCode, fallback);
    }

    private static MaxioApiException TranslateRaw(ApiException<RawError> ex)
    {
        var statusCode = (int)ex.StatusCode;
        var body = DescribeBody(ex.Error.ReadAsString());
        return new MaxioApiException(
            statusCode,
            string.IsNullOrWhiteSpace(body) ? $"The billing provider returned HTTP {statusCode}." : body);
    }

    private static MaxioApiException TranslateDeser(ResponseDeserializationException ex) =>
        new((int)ex.StatusCode, "The billing provider returned a response that could not be processed.");

    private static MaxioApiException TranslateTimeout(SdkTimeoutException ex) =>
        new(504, "The billing provider did not respond in time.", transient: true);

    private static MaxioApiException TranslateConnection(SdkConnectionException ex) =>
        new(502, "The billing provider could not be reached.", transient: true);

    private static MaxioApiException TranslateAuth(AuthSchemeException ex) =>
        new(502, "The billing provider credentials are missing or rejected.");

    private static string DescribeBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errors))
                {
                    if (errors.ValueKind == JsonValueKind.Array)
                    {
                        return Join(errors.EnumerateArray().Select(e =>
                            e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : e.ToString()));
                    }

                    if (errors.ValueKind == JsonValueKind.Object)
                    {
                        return Join(errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
                    }

                    return errors.ToString();
                }

                if (root.TryGetProperty("error", out var error))
                {
                    return error.ToString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 500 ? body[..500] : body;
    }

    private static string Join(IEnumerable<string> values) =>
        string.Join("; ", values.Where(v => !string.IsNullOrWhiteSpace(v)));

    private static decimal? ReadQuantity(Quantity1? quantity)
    {
        if (quantity is null)
        {
            return null;
        }

        if (quantity.TryGetInt(out var intValue))
        {
            return intValue;
        }

        if (quantity.TryGetString(out var stringValue)
            && decimal.TryParse(stringValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var decimalValue))
        {
            return decimalValue;
        }

        return null;
    }

    private static string CustomerReference(string shopperKey) => $"eshop:{shopperKey}";

    private static long ToCents(decimal amount) =>
        (long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);

    private static int ToMinorUnits(decimal amount) =>
        (int)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);

    private static string Slugify(string value)
    {
        var lower = value.Trim().ToLowerInvariant();
        var slug = new string(lower.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        slug = slug.Trim('-');
        if (slug.Length == 0)
        {
            slug = "plan";
        }

        return slug.Length > 80 ? slug[..80].Trim('-') : slug;
    }

    private static (string FirstName, string LastName) SplitName(string userName)
    {
        var local = userName;
        var at = local.IndexOf('@');
        if (at >= 0)
        {
            local = local[..at];
        }

        var parts = local.Split(new[] { '.', '+', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return (Capitalize(parts[0]), Capitalize(parts[^1]));
        }

        return (Capitalize(parts.FirstOrDefault() ?? "Customer"), "Customer");
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value)
            ? value
            : char.ToUpperInvariant(value[0]) + value[1..];

    private static PlanDto ToPlanDto(Product product) => new()
    {
        Id = product.Id ?? 0,
        Name = product.Name ?? string.Empty,
        Handle = product.Handle ?? string.Empty,
        PriceInCents = product.PriceInCents ?? 0,
        Price = (product.PriceInCents ?? 0) / 100m,
        Interval = product.Interval ?? 0,
        IntervalUnit = product.IntervalUnit?.Value ?? string.Empty,
        ProductFamilyId = product.ProductFamily?.Id,
        ProductFamilyHandle = product.ProductFamily?.Handle
    };

    private static SubscriptionDto ToSubscriptionDto(Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        Reference = subscription.Reference,
        State = subscription.State?.Value ?? string.Empty,
        Paid = subscription.BalanceInCents is <= 0,
        BalanceInCents = subscription.BalanceInCents,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        ProductHandle = subscription.Product?.Handle,
        CustomerReference = subscription.Customer?.Reference
    };
}
