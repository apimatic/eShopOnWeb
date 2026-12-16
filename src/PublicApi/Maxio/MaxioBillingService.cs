using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var responses = await CallRaw(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: ct));

            if (responses.Count == 0)
            {
                break;
            }

            foreach (var response in responses)
            {
                if (response.Product is { } product)
                {
                    plans.Add(MapPlan(product));
                }
            }

            if (responses.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
            }
        }

        return new PlanListResult(plans, truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string username,
        string planHandle,
        string? idempotencyKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioOperationException(400, "planHandle is required.");
        }

        var plan = await FindPlanAsync(planHandle, ct)
            ?? throw new MaxioOperationException(400, $"Plan handle '{planHandle}' is not one of the available plans.");

        var site = await ReadSiteAsync(ct);
        var collectionMethod = site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;

        var claimKey = Hash($"subscribe|{username}|{plan.Handle}|{idempotencyKey}");
        var subscriptionReference = Guid.NewGuid().ToString("N");
        var claim = await ClaimAsync(claimKey, ct, subscriptionReference);

        try
        {
            var link = await _db.MaxioCustomerLinks.FindAsync([username], ct);
            CustomerAttributes? attributes = null;

            if (link is null)
            {
                var user = await _users.FindByNameAsync(username);
                var email = user?.Email ?? username;
                var localPart = email.Split('@')[0];
                attributes = new CustomerAttributes
                {
                    FirstName = string.IsNullOrWhiteSpace(localPart) ? username : localPart,
                    LastName = "Shopper",
                    Email = email
                };
            }

            var request = new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = link?.CustomerId,
                        CustomerAttributes = attributes,
                        PaymentCollectionMethod = collectionMethod,
                        Reference = subscriptionReference
                    }
                }
            };

            SubscriptionResponse response;

            try
            {
                response = await CallTyped<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(request, cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var reconciled = await TryFindSubscriptionAsync(subscriptionReference, ct);
                if (reconciled is null)
                {
                    throw;
                }

                response = reconciled;
            }

            var subscription = response.Subscription
                ?? throw new MaxioOperationException(502, "Maxio returned no subscription for the signup.");

            if (subscription.Customer?.Id is int customerId)
            {
                await UpsertCustomerLinkAsync(username, customerId, ct);
            }

            await ReleaseClaimAsync(claim, ct);
            return MapSubscription(subscription);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var subscription = await ReadOwnedSubscriptionAsync(username, subscriptionId, ct);
        if (subscription.BalanceInCents is null)
        {
            throw new MaxioOperationException(422, "Maxio did not return the subscription balance.");
        }

        return MapSubscription(subscription);
    }

    public async Task<SubscriptionDto> PauseAsync(string username, int subscriptionId, CancellationToken ct)
    {
        await ReadOwnedSubscriptionAsync(username, subscriptionId, ct);
        var claim = await ClaimAsync($"pause:{subscriptionId}", ct);

        try
        {
            SubscriptionResponse response;

            try
            {
                response = await CallTyped<SubscriptionResponse, PauseSubscriptionError>(
                    () => _client.SubscriptionStatus.PauseSubscription(
                        new PauseSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var current = await TryReadSubscriptionAsync(subscriptionId, ct);
                if (current?.State == SubscriptionState.OnHold)
                {
                    response = new SubscriptionResponse { Subscription = current };
                }
                else
                {
                    throw;
                }
            }

            var subscription = response.Subscription
                ?? throw new MaxioOperationException(502, "Maxio returned no subscription after pausing.");
            await ReleaseClaimAsync(claim, ct);
            return MapSubscription(subscription);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<SubscriptionDto> ResumeAsync(string username, int subscriptionId, CancellationToken ct)
    {
        await ReadOwnedSubscriptionAsync(username, subscriptionId, ct);
        var claim = await ClaimAsync($"resume:{subscriptionId}", ct);

        try
        {
            SubscriptionResponse response;

            try
            {
                response = await CallTyped<SubscriptionResponse, ResumeSubscriptionError>(
                    () => _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            CalendarBillingResumptionCharge = ResumptionCharge.Prorated
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var current = await TryReadSubscriptionAsync(subscriptionId, ct);
                if (current is not null && current.State != SubscriptionState.OnHold)
                {
                    response = new SubscriptionResponse { Subscription = current };
                }
                else
                {
                    throw;
                }
            }

            var subscription = response.Subscription
                ?? throw new MaxioOperationException(502, "Maxio returned no subscription after resuming.");
            await ReleaseClaimAsync(claim, ct);
            return MapSubscription(subscription);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<SubscriptionDto> CancelAsync(string username, int subscriptionId, CancellationToken ct)
    {
        await ReadOwnedSubscriptionAsync(username, subscriptionId, ct);
        var claim = await ClaimAsync($"cancel:{subscriptionId}", ct);

        try
        {
            SubscriptionResponse response;

            try
            {
                response = await CallTyped<SubscriptionResponse, CancelSubscriptionError>(
                    () => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest { Subscription = new CancellationOptions() }
                        },
                        cancellationToken: ct),
                    error => error.TryGetCancelSubscriptionErrorResponse(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var current = await TryReadSubscriptionAsync(subscriptionId, ct);
                if (current?.State == SubscriptionState.Canceled)
                {
                    response = new SubscriptionResponse { Subscription = current };
                }
                else
                {
                    throw;
                }
            }

            var subscription = response.Subscription
                ?? throw new MaxioOperationException(502, "Maxio returned no subscription after canceling.");
            await ReleaseClaimAsync(claim, ct);
            return MapSubscription(subscription);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<SubscriptionDto> RestartAsync(string username, int subscriptionId, CancellationToken ct)
    {
        await ReadOwnedSubscriptionAsync(username, subscriptionId, ct);
        var claim = await ClaimAsync($"restart:{subscriptionId}", ct);

        try
        {
            SubscriptionResponse response;

            try
            {
                response = await CallTyped<SubscriptionResponse, ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var current = await TryReadSubscriptionAsync(subscriptionId, ct);
                if (current is not null && IsActive(current.State))
                {
                    response = new SubscriptionResponse { Subscription = current };
                }
                else
                {
                    throw;
                }
            }

            var subscription = response.Subscription
                ?? throw new MaxioOperationException(502, "Maxio returned no subscription after restarting.");
            await ReleaseClaimAsync(claim, ct);
            return MapSubscription(subscription);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<SubscriptionDto> SwitchAsync(
        string username,
        int subscriptionId,
        string planHandle,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioOperationException(400, "planHandle is required.");
        }

        var current = await ReadOwnedSubscriptionAsync(username, subscriptionId, ct);
        var target = await FindPlanAsync(planHandle, ct)
            ?? throw new MaxioOperationException(400, $"Plan handle '{planHandle}' is not one of the available plans.");

        if (string.Equals(current.Product?.Handle, target.Handle, StringComparison.OrdinalIgnoreCase))
        {
            throw new MaxioOperationException(400, "The subscription is already on the requested plan.");
        }

        var claim = await ClaimAsync($"switch:{subscriptionId}", ct);

        try
        {
            if (current.State == SubscriptionState.Canceled)
            {
                await CallTyped<SubscriptionResponse, ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }

            SubscriptionResponse response;

            try
            {
                response = await CallTyped<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = target.Handle,
                                    PreservePeriod = false
                                }
                            }
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var after = await TryReadSubscriptionAsync(subscriptionId, ct);
                if (after is not null &&
                    string.Equals(after.Product?.Handle, target.Handle, StringComparison.OrdinalIgnoreCase))
                {
                    response = new SubscriptionResponse { Subscription = after };
                }
                else
                {
                    throw;
                }
            }

            var subscription = response.Subscription
                ?? throw new MaxioOperationException(502, "Maxio returned no subscription after switching plans.");
            await ReleaseClaimAsync(claim, ct);
            return MapSubscription(subscription);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<UsageDayResult> GetUsageAsync(
        string username,
        int subscriptionId,
        string dateText,
        CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new MaxioOperationException(400, "date must be a real calendar date in YYYY-MM-DD format.");
        }

        await ReadOwnedSubscriptionAsync(username, subscriptionId, ct);

        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct));

        var results = new List<UsageComponentDto>();
        var truncated = false;

        foreach (var response in components)
        {
            var component = response.Component;
            if (component?.Kind != ComponentKind.MeteredComponent)
            {
                continue;
            }

            var componentId = component.ComponentId ?? component.Id;
            if (componentId is null)
            {
                continue;
            }

            var quantity = 0;
            var count = 0;

            for (var page = 1; page <= MaxPages; page++)
            {
                var usages = await CallRaw(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: ct));

                if (usages.Count == 0)
                {
                    break;
                }

                foreach (var usageResponse in usages)
                {
                    quantity += ReadQuantity(usageResponse.Usage.Quantity);
                    count++;
                }

                if (usages.Count < PageSize)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    truncated = true;
                }
            }

            results.Add(new UsageComponentDto(componentId, component.Name, quantity, count));
        }

        return new UsageDayResult(
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            results,
            results.Sum(r => r.Quantity),
            truncated);
    }

    public async Task<PlanDto> CreatePlanAsync(string username, CreatePlanInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new MaxioOperationException(400, "name is required.");
        }

        if (input.MonthlyPrice < 0)
        {
            throw new MaxioOperationException(400, "monthlyPrice cannot be negative.");
        }

        var brands = await _brands.ListAsync(ct);
        var brand = input.BrandId > 0
            ? brands.FirstOrDefault(b => b.Id == input.BrandId)
            : !string.IsNullOrWhiteSpace(input.Brand)
                ? brands.FirstOrDefault(b => string.Equals(b.Brand, input.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                : null;

        if (brand is null)
        {
            throw new MaxioOperationException(
                400,
                input.BrandId > 0
                    ? $"Brand {input.BrandId} is not in the shop's catalog."
                    : $"Brand '{input.Brand}' is not in the shop's catalog.");
        }

        var fingerprint = Hash($"{username}|{input.Name.Trim()}|{input.MonthlyPrice}|{brand.Id}");
        var claimKey = $"plan-{fingerprint}";
        var claim = await ClaimAsync(claimKey, ct);

        try
        {
            var familyHandle = $"brand-{brand.Id}";
            var family = await FindFamilyAsync(familyHandle, ct);

            if (family is null)
            {
                try
                {
                    var familyResponse = await CallTyped<ProductFamilyResponse, CreateProductFamilyError>(
                        () => _client.ProductFamilies.CreateProductFamily(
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
                            cancellationToken: ct),
                        error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
                    family = familyResponse.ProductFamily;
                }
                catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
                {
                    family = await FindFamilyAsync(familyHandle, ct);
                }

                if (family is null)
                {
                    throw new MaxioOperationException(502, "Maxio did not return the product family for the brand.");
                }
            }

            if (family.Id is not int familyId)
            {
                throw new MaxioOperationException(502, "Maxio returned a product family without an id.");
            }

            var priceInCents = ToCents(input.MonthlyPrice);
            var description = string.IsNullOrWhiteSpace(input.Description)
                ? $"{input.Name.Trim()} subscription plan"
                : input.Description.Trim();

            var request = new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = input.Name.Trim(),
                        Description = description,
                        PriceInCents = priceInCents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = claimKey,
                        RequireCreditCard = false
                    }
                }
            };

            ProductResponse productResponse;

            try
            {
                productResponse = await CallTyped<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(request, cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var reconciled = await TryReadProductByHandleAsync(claimKey, ct);
                if (reconciled is null)
                {
                    throw;
                }

                productResponse = reconciled;
            }

            var product = productResponse.Product
                ?? throw new MaxioOperationException(502, "Maxio returned no product for the new plan.");
            await ReleaseClaimAsync(claim, ct);
            return MapPlan(product);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(
        int planId,
        string currency,
        decimal price,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new MaxioOperationException(400, "currency is required.");
        }

        if (price < 0)
        {
            throw new MaxioOperationException(400, "price cannot be negative.");
        }

        var site = await ReadSiteAsync(ct);
        var allowedCurrencies = new List<string>();
        if (!string.IsNullOrWhiteSpace(site.Currency))
        {
            allowedCurrencies.Add(site.Currency);
        }

        if (site.NonPrimaryCurrencies is not null)
        {
            allowedCurrencies.AddRange(site.NonPrimaryCurrencies);
        }

        if (!allowedCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MaxioOperationException(400, $"Currency '{currency}' is not one of the site's currencies.");
        }

        var productResponse = await CallRaw(() => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId },
            cancellationToken: ct));
        var product = productResponse.Product
            ?? throw new MaxioOperationException(404, $"Plan {planId} was not found.");

        var pricePointId = product.DefaultProductPricePointId;
        if (pricePointId is null)
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var pricePoints = await CallRaw(() => _client.ProductPricePoints.ListProductPricePoints(
                    new ListProductPricePointsRequest { ProductId = planId, Page = page, PerPage = PageSize },
                    cancellationToken: ct));

                if (pricePoints.PricePoints.Count == 0)
                {
                    break;
                }

                pricePointId = pricePoints.PricePoints
                    .FirstOrDefault(p => p.Type == PricePointType.Default)?.Id;

                if (pricePointId is not null)
                {
                    break;
                }

                if (pricePoints.PricePoints.Count < PageSize)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    throw new MaxioOperationException(
                        422,
                        $"Plan {planId} has no default price point to price in {currency} within the page cap.");
                }
            }
        }

        if (pricePointId is null)
        {
            throw new MaxioOperationException(422, $"Plan {planId} has no default price point to price in {currency}.");
        }

        var normalizedCurrency = currency.Trim().ToUpperInvariant();
        var claim = await ClaimAsync($"currency-price:{planId}:{normalizedCurrency}", ct);

        try
        {
            CurrencyPricesResponse response;

            try
            {
                response = await CallTyped<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId.Value,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices =
                                [
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = normalizedCurrency,
                                        Price = ToCents(price),
                                        Role = CurrencyPriceRole.Baseline
                                    }
                                ]
                            }
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorArrayMapResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var reconciled = await TryReadCurrencyPriceAsync(planId, pricePointId.Value, normalizedCurrency, ct);
                if (reconciled is null)
                {
                    throw;
                }

                response = new CurrencyPricesResponse { CurrencyPrices = [reconciled] };
            }

            var created = response.CurrencyPrices
                .FirstOrDefault(p => string.Equals(p.Currency, normalizedCurrency, StringComparison.OrdinalIgnoreCase))
                ?? response.CurrencyPrices.FirstOrDefault()
                ?? throw new MaxioOperationException(502, "Maxio returned no currency price.");

            await ReleaseClaimAsync(claim, ct);
            return new CurrencyPriceDto(created.Id, created.Currency, created.Price, created.Role?.Value);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(
        int subscriptionId,
        string dateText,
        CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new MaxioOperationException(400, "date must be a real calendar date in YYYY-MM-DD format.");
        }

        var requested = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        await CallRaw(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct));

        var claim = await ClaimAsync($"next-billing-date:{subscriptionId}", ct);

        try
        {
            SubscriptionResponse response;

            try
            {
                response = await CallTyped<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { NextBillingAt = requested }
                            }
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponseModel(out var body) ? Describe(body) : null);
            }
            catch (MaxioOperationException ex) when (ex.OutcomeUnknown)
            {
                var current = await TryReadSubscriptionAsync(subscriptionId, ct);
                if (current?.CurrentPeriodEndsAt is DateTimeOffset endsAt &&
                    DateOnly.FromDateTime(endsAt.UtcDateTime) == date)
                {
                    response = new SubscriptionResponse { Subscription = current };
                }
                else
                {
                    throw;
                }
            }

            var subscription = response.Subscription
                ?? throw new MaxioOperationException(502, "Maxio returned no subscription after updating the billing date.");
            await ReleaseClaimAsync(claim, ct);
            return MapSubscription(subscription);
        }
        catch (MaxioOperationException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    private async Task<PlanDto?> FindPlanAsync(string handle, CancellationToken ct)
    {
        var result = await ListPlansAsync(ct);
        return result.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var response = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
        return response.Site;
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(),
            cancellationToken: ct));

        return families
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f is not null &&
                string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<Subscription> ReadOwnedSubscriptionAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var response = await CallRaw(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct));

        var subscription = response.Subscription
            ?? throw new MaxioOperationException(502, "Maxio returned no subscription.");

        var link = await _db.MaxioCustomerLinks.FindAsync([username], ct);
        if (link is null || subscription.Customer?.Id != link.CustomerId)
        {
            throw new MaxioOperationException(404, "Subscription not found for this shopper.");
        }

        return subscription;
    }

    private async Task<SubscriptionResponse?> TryFindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await CallTyped<SubscriptionResponse, FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: ct),
                error => error.TryGetNoContent(out _) ? "No subscription was found for the reference." : null);
        }
        catch (MaxioOperationException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
        catch (MaxioOperationException)
        {
            return null;
        }
    }

    private async Task<Subscription?> TryReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await CallRaw(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct));
            return response.Subscription;
        }
        catch (MaxioOperationException)
        {
            return null;
        }
    }

    private async Task<ProductResponse?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return await CallRaw(() => _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: ct));
        }
        catch (MaxioOperationException)
        {
            return null;
        }
    }

    private async Task<CurrencyPrice?> TryReadCurrencyPriceAsync(
        int productId,
        int pricePointId,
        string currency,
        CancellationToken ct)
    {
        try
        {
            var response = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = productId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true
                },
                cancellationToken: ct));

            return response.PricePoint.CurrencyPrices?
                .FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }
        catch (MaxioOperationException)
        {
            return null;
        }
    }

    private async Task<BillingClaim> ClaimAsync(string claimKey, CancellationToken ct, string? reference = null)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        var stale = await _db.BillingClaims
            .Where(c => c.ClaimKey == claimKey && c.CreatedAt < cutoff)
            .ToListAsync(ct);

        if (stale.Count > 0)
        {
            _db.BillingClaims.RemoveRange(stale);
            await _db.SaveChangesAsync(ct);
        }

        var claim = new BillingClaim
        {
            ClaimKey = claimKey,
            Reference = reference,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.BillingClaims.Add(claim);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new MaxioOperationException(409, "A request for this operation is already in progress.", ex);
        }

        return claim;
    }

    private async Task ReleaseClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        try
        {
            var tracked = await _db.BillingClaims.FindAsync([claim.ClaimKey], ct);
            if (tracked is not null)
            {
                _db.BillingClaims.Remove(tracked);
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim {ClaimKey}.", claim.ClaimKey);
        }
    }

    private async Task UpsertCustomerLinkAsync(string username, int customerId, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FindAsync([username], ct);
        if (link is null)
        {
            _db.MaxioCustomerLinks.Add(new MaxioCustomerLink
            {
                Username = username,
                CustomerId = customerId,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            link.CustomerId = customerId;
        }

        await _db.SaveChangesAsync(ct);
    }

    private static bool IsActive(SubscriptionState? state) =>
        state == SubscriptionState.Active || state == SubscriptionState.Trialing;

    private static int ReadQuantity(QuantityAllocationPreviewItem? quantity)
    {
        if (quantity is null)
        {
            return 0;
        }

        if (quantity.TryGetInt(out var intValue))
        {
            return intValue;
        }

        if (quantity.TryGetString(out var stringValue) &&
            int.TryParse(stringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static int ToCents(decimal amount) =>
        checked((int)Math.Round(amount * 100m, MidpointRounding.AwayFromZero));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static PlanDto MapPlan(Product product) => new(
        product.Id,
        product.Handle,
        product.Name,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value,
        product.ProductFamily?.Handle,
        product.ProductFamily?.Name);

    private static SubscriptionDto MapSubscription(Subscription subscription)
    {
        var balance = subscription.BalanceInCents;
        return new SubscriptionDto(
            subscription.Id,
            subscription.State?.Value,
            balance is <= 0,
            balance,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.CurrentPeriodEndsAt,
            subscription.Currency);
    }

    private static string? Describe(ErrorListResponseModel? body) =>
        body is null || body.Errors.Count == 0 ? null : string.Join("; ", body.Errors);

    private static string? Describe(ErrorArrayMapResponseModel? body) =>
        body?.Errors is null || body.Errors.Count == 0
            ? null
            : string.Join("; ", body.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));

    private static string? Describe(SingleErrorResponseModel? body) => body?.Error;

    private static string? Describe(CancelSubscriptionErrorResponse? body) =>
        body?.Match(
            onErrorListResponseModel: value => Describe(value),
            onSingleErrorResponseModel: value => Describe(value),
            otherwise: _ => null);

    private static async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(ex.StatusCode, ex.Error.ReadAsString(), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(ex.StatusCode, ex.Message, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw FromStatus(HttpStatusCode.GatewayTimeout, ex.Message, ex, outcomeUnknown: true);
        }
        catch (SdkConnectionException ex)
        {
            throw FromStatus(HttpStatusCode.BadGateway, ex.Message, ex, outcomeUnknown: true);
        }
        catch (AuthSchemeException ex)
        {
            throw FromStatus(HttpStatusCode.BadGateway, ex.Message, ex);
        }
    }

    private static async Task<T> CallTyped<T, TError>(
        Func<Task<T>> call,
        Func<TError, string?> detail) where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            throw FromStatus(ex.StatusCode, detail(ex.Error) ?? ex.Message, ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(ex.StatusCode, ex.Error.ReadAsString(), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(ex.StatusCode, ex.Message, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw FromStatus(HttpStatusCode.GatewayTimeout, ex.Message, ex, outcomeUnknown: true);
        }
        catch (SdkConnectionException ex)
        {
            throw FromStatus(HttpStatusCode.BadGateway, ex.Message, ex, outcomeUnknown: true);
        }
        catch (AuthSchemeException ex)
        {
            throw FromStatus(HttpStatusCode.BadGateway, ex.Message, ex);
        }
    }

    private static MaxioOperationException FromStatus(
        HttpStatusCode status,
        string? detail,
        Exception inner,
        bool outcomeUnknown = false)
    {
        var code = (int)status;
        var mapped = code switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 500 => 502,
            _ => code
        };

        var message = string.IsNullOrWhiteSpace(detail)
            ? $"Maxio returned HTTP {code}."
            : detail.Trim();

        return new MaxioOperationException(mapped, message, inner, outcomeUnknown);
    }

    private static MaxioOperationException FromDeserialization(ResponseDeserializationException ex)
    {
        var code = (int)ex.StatusCode;
        var successBody = code is >= 200 and < 300;
        return new MaxioOperationException(
            successBody ? 502 : code,
            "Maxio returned a response that could not be read.",
            ex,
            outcomeUnknown: successBody);
    }
}
