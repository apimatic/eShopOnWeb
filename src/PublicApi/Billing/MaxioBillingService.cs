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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using AnyOfComponentId = MaxioAdvancedBilling.Models.AnyOf.ComponentIdCloneComponentPricePoint;
using AnyOfPricePointId = MaxioAdvancedBilling.Models.AnyOf.PricePointIdCloneComponentPricePoint;
using AnyOfProductId = MaxioAdvancedBilling.Models.AnyOf.ProductId;
using AnyOfResume = MaxioAdvancedBilling.Models.AnyOf.Resume;
using AnyOfSubscriptionIdOrReference = MaxioAdvancedBilling.Models.AnyOf.SubscriptionIdOrReference;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class MaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 20;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly IBillingCommandClaims _claims;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        IRepository<CatalogBrand> brands,
        IBillingCommandClaims claims,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _claims = claims;
        _logger = logger;
    }

    public async Task<PlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var (products, complete) = await ListAllProductsAsync(includeArchived: false, cancellationToken);
        var brands = await _brands.ListAsync(cancellationToken);
        var brandMap = brands
            .Where(brand => brand.Id > 0)
            .ToDictionary(brand => $"brand-{brand.Id}", brand => brand.Brand, StringComparer.OrdinalIgnoreCase);

        return new PlansResponse
        {
            Complete = complete,
            Plans = products.Select(product => MapPlan(product, ResolveBrand(product, brandMap))).ToList(),
        };
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string email,
        string? planHandle,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(400, "planHandle is required.");
        }

        var (products, _) = await ListAllProductsAsync(includeArchived: false, cancellationToken);
        var plan = products.FirstOrDefault(product =>
            string.Equals(product.Handle, planHandle, StringComparison.Ordinal));

        if (plan is null)
        {
            throw new BillingException(400, "The requested plan handle is not available.");
        }

        var customer = await ResolveCustomerAsync(email, cancellationToken);
        if (customer.Id is null)
        {
            throw new BillingException(422, "Maxio did not return a customer id.");
        }

        var site = await ReadSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;
        var reference = BuildSubscriptionReference(email);
        var claimKey = $"subscribe:{email}:{planHandle}:{idempotencyKey}";

        if (!await _claims.TryClaimAsync(claimKey, "subscribe", email, planHandle!, idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This subscription request is already being processed.");
        }

        _logger.LogInformation("Creating Maxio subscription on plan {PlanHandle}", planHandle);

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customer.Id,
                            Reference = reference,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            return MapSubscription(response.Subscription, requireBalance: false);
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "subscribe");
        }
        catch (SdkException exception)
        {
            var settled = await TryFindSubscriptionAsync(reference, cancellationToken);
            if (settled is not null)
            {
                return MapSubscription(settled, requireBalance: false);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "subscribe");
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(
        int subscriptionId,
        string email,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        EnsureOwned(subscription, email);
        return MapSubscription(subscription, requireBalance: true);
    }

    public async Task<SubscriptionDto> PauseAsync(
        int subscriptionId,
        string email,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        EnsureOwned(subscription, email);

        var claimKey = $"pause:{subscriptionId}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "pause", email, subscriptionId.ToString(CultureInfo.InvariantCulture), idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This pause request is already being processed.");
        }

        try
        {
            var response = await _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new PauseRequest(),
                },
                cancellationToken: cancellationToken);

            return MapSubscription(response.Subscription, requireBalance: false);
        }
        catch (ApiException<PauseSubscriptionError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "pause subscription");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled?.State == SubscriptionState.OnHold)
            {
                return MapSubscription(settled, requireBalance: false);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "pause subscription");
        }
    }

    public async Task<SubscriptionDto> ResumeAsync(
        int subscriptionId,
        string email,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        EnsureOwned(subscription, email);

        if (subscription!.State != SubscriptionState.OnHold)
        {
            throw new BillingException(409, "Only a paused subscription can be resumed.");
        }

        var claimKey = $"resume:{subscriptionId}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "resume", email, subscriptionId.ToString(CultureInfo.InvariantCulture), idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This resume request is already being processed.");
        }

        try
        {
            var response = await _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);

            return MapSubscription(response.Subscription, requireBalance: false);
        }
        catch (ApiException<ResumeSubscriptionError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "resume subscription");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled?.State == SubscriptionState.Active || settled?.State == SubscriptionState.Trialing)
            {
                return MapSubscription(settled, requireBalance: false);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "resume subscription");
        }
    }

    public async Task<SubscriptionDto> CancelAsync(
        int subscriptionId,
        string email,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        EnsureOwned(subscription, email);

        if (subscription!.State == SubscriptionState.Canceled)
        {
            throw new BillingException(409, "The subscription is already canceled.");
        }

        var claimKey = $"cancel:{subscriptionId}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "cancel", email, subscriptionId.ToString(CultureInfo.InvariantCulture), idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This cancellation request is already being processed.");
        }

        try
        {
            var response = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new CancellationRequest
                    {
                        Subscription = new CancellationOptions
                        {
                            CancellationMessage = "Canceled by shopper",
                        },
                    },
                },
                cancellationToken: cancellationToken);

            return MapSubscription(response.Subscription, requireBalance: false);
        }
        catch (ApiException<CancelSubscriptionError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.Typed(exception, DescribeCancelError(exception.Error), "cancel subscription");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled?.State == SubscriptionState.Canceled)
            {
                return MapSubscription(settled, requireBalance: false);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "cancel subscription");
        }
    }

    public async Task<SubscriptionDto> RestartAsync(
        int subscriptionId,
        string email,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        EnsureOwned(subscription, email);

        if (subscription!.State != SubscriptionState.Canceled &&
            subscription.State != SubscriptionState.Unpaid &&
            subscription.State != SubscriptionState.TrialEnded)
        {
            throw new BillingException(409, "The subscription cannot be restarted from its current state.");
        }

        var claimKey = $"restart:{subscriptionId}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "restart", email, subscriptionId.ToString(CultureInfo.InvariantCulture), idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This restart request is already being processed.");
        }

        try
        {
            var response = await _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new ReactivateSubscriptionRequest
                    {
                        PreserveBalance = false,
                        Resume = AnyOfResume.Bool(true),
                    },
                },
                cancellationToken: cancellationToken);

            return MapSubscription(response.Subscription, requireBalance: false);
        }
        catch (ApiException<ReactivateSubscriptionError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "restart subscription");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled?.State == SubscriptionState.Active || settled?.State == SubscriptionState.Trialing)
            {
                return MapSubscription(settled, requireBalance: false);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "restart subscription");
        }
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(
        int subscriptionId,
        string email,
        string? planHandle,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(400, "planHandle is required.");
        }

        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        EnsureOwned(subscription, email);

        var (products, _) = await ListAllProductsAsync(includeArchived: false, cancellationToken);
        var target = products.FirstOrDefault(product =>
            string.Equals(product.Handle, planHandle, StringComparison.Ordinal));

        if (target is null)
        {
            throw new BillingException(400, "The requested plan handle is not available.");
        }

        if (target.Id == subscription!.Product?.Id ||
            string.Equals(target.Handle, subscription.Product?.Handle, StringComparison.Ordinal))
        {
            throw new BillingException(400, "The subscription is already on that plan.");
        }

        var claimKey = $"switch:{subscriptionId}:{planHandle}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "switch", email, subscriptionId.ToString(CultureInfo.InvariantCulture), idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This plan change request is already being processed.");
        }

        try
        {
            if (subscription.State == SubscriptionState.Active || subscription.State == SubscriptionState.Trialing)
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = target.Handle,
                                PreservePeriod = false,
                            },
                        },
                    },
                    cancellationToken: cancellationToken);

                return MapSubscription(migrated.Subscription, requireBalance: false);
            }

            var updated = await _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription
                        {
                            ProductHandle = target.Handle,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            return MapSubscription(updated.Subscription, requireBalance: false);
        }
        catch (ApiException<MigrateSubscriptionProductError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "switch plan");
        }
        catch (ApiException<UpdateSubscriptionError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "switch plan");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (string.Equals(settled?.Product?.Handle, target.Handle, StringComparison.Ordinal))
            {
                return MapSubscription(settled, requireBalance: false);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "switch plan");
        }
    }

    public async Task<UsageDayDto> GetUsageAsync(
        int subscriptionId,
        string email,
        string? dateText,
        CancellationToken cancellationToken)
    {
        if (!TryParseDate(dateText, out var date))
        {
            throw new BillingException(400, "date must be a valid YYYY-MM-DD date.");
        }

        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        EnsureOwned(subscription, email);

        var from = new DateTimeOffset(date, TimeSpan.Zero);
        var to = from.AddDays(1).AddSeconds(-1);
        var response = new UsageDayDto
        {
            SubscriptionId = subscriptionId,
            Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            From = from,
            To = to,
            Complete = true,
        };

        IReadOnlyList<SubscriptionComponentResponse> components;
        try
        {
            components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest
                {
                    SubscriptionId = subscriptionId,
                },
                cancellationToken: cancellationToken);
        }
        catch (SdkException exception)
        {
            throw BillingException.From(exception, "list subscription components");
        }

        foreach (var componentResponse in components)
        {
            var component = componentResponse.Component;
            if (component?.Kind != ComponentKind.MeteredComponent || component.ComponentId is null)
            {
                continue;
            }

            var componentUsage = new UsageComponentDto
            {
                ComponentId = component.ComponentId,
                Name = component.Name,
                UnitName = component.UnitName,
            };

            for (var page = 1; page <= MaxPages; page++)
            {
                IReadOnlyList<UsageResponse> usages;
                try
                {
                    usages = await _client.SubscriptionComponents.ListUsages(
                        new ListUsagesRequest
                        {
                            SubscriptionIdOrReference = AnyOfSubscriptionIdOrReference.Int(subscriptionId),
                            ComponentId = AnyOfComponentId.Int(component.ComponentId.Value),
                            SinceDate = from,
                            UntilDate = to,
                            Page = page,
                            PerPage = PerPage,
                        },
                        cancellationToken: cancellationToken);
                }
                catch (SdkException exception)
                {
                    throw BillingException.From(exception, "list usage");
                }

                foreach (var usageResponse in usages)
                {
                    var usage = usageResponse.Usage;
                    componentUsage.Quantity += ReadUsageQuantity(usage.Quantity);
                    componentUsage.OverageQuantity += usage.OverageQuantity ?? 0;
                }

                if (usages.Count < PerPage)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    response.Complete = false;
                }
            }

            response.Components.Add(componentUsage);
            response.TotalQuantity += componentUsage.Quantity;
            response.TotalOverageQuantity += componentUsage.OverageQuantity;
        }

        return response;
    }

    public async Task<PlanDto> CreatePlanAsync(
        CreatePlanRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(400, "name is required.");
        }

        var monthlyPriceInCents = ResolvePriceInCents(
            request.MonthlyPriceInCents,
            request.MonthlyPrice,
            request.Price);

        if (monthlyPriceInCents < 0)
        {
            throw new BillingException(400, "monthlyPriceInCents must be zero or greater.");
        }

        var brand = await ResolveBrandAsync(request, cancellationToken);
        if (brand is null)
        {
            throw new BillingException(400, "brandId does not identify a catalog brand.");
        }

        var claimKey = $"plan:{brand.Id}:{name}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "create plan", "staff", name, idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This plan creation request is already being processed.");
        }

        var handle = BuildProductHandle(name, brand.Id);

        try
        {
            var family = await FindOrCreateFamilyAsync(brand, cancellationToken);

            var response = await _client.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            Handle = handle,
                            PriceInCents = monthlyPriceInCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            return MapPlan(response.Product, brand.Brand);
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw;
        }
        catch (ApiException<CreateProductError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "create plan");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadProductByHandleAsync(handle, cancellationToken);
            if (settled is not null)
            {
                return MapPlan(settled, brand.Brand);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "create plan");
        }
    }

    public async Task<CurrencyPricesDto> CreateCurrencyPriceAsync(
        int planId,
        CreateCurrencyPriceRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new BillingException(400, "currency is required.");
        }

        if (request.PriceInCents < 0)
        {
            throw new BillingException(400, "priceInCents must be zero or greater.");
        }

        var priceInCents = ResolvePriceInCents(request.PriceInCents, null, request.Price);
        if (priceInCents < 0)
        {
            throw new BillingException(400, "priceInCents must be zero or greater.");
        }

        var (products, _) = await ListAllProductsAsync(includeArchived: true, cancellationToken);
        var product = products.FirstOrDefault(item => item.Id == planId);
        if (product?.Id is null)
        {
            throw new BillingException(404, "The plan was not found.");
        }

        var pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
        if (pricePointId is null)
        {
            throw new BillingException(422, "The plan has no product price point to price.");
        }

        var site = await ReadSiteAsync(cancellationToken);
        var siteCurrencies = new List<string>();
        if (!string.IsNullOrWhiteSpace(site.Currency))
        {
            siteCurrencies.Add(site.Currency);
        }

        if (site.NonPrimaryCurrencies is not null)
        {
            siteCurrencies.AddRange(site.NonPrimaryCurrencies);
        }

        if (!siteCurrencies.Any(item => string.Equals(item, currency, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BillingException(400, "currency is not configured on the Maxio site.");
        }

        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(400, "currency must differ from the site's primary currency.");
        }

        var pricePoint = await ReadProductPricePointAsync(product.Id.Value, pricePointId.Value, cancellationToken);
        if (pricePoint.TrialPriceInCents is not null || pricePoint.InitialChargeInCents is not null)
        {
            throw new BillingException(400, "This plan has trial or initial charges; this endpoint prices the recurring baseline only.");
        }

        var claimKey = $"currency:{planId}:{currency}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "create currency price", "staff", planId.ToString(CultureInfo.InvariantCulture), idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This currency price request is already being processed.");
        }

        try
        {
            var response = await _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId.Value,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices =
                        [
                            new CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = priceInCents,
                                Role = CurrencyPriceRole.Baseline,
                            },
                        ],
                    },
                },
                cancellationToken: cancellationToken);

            return MapCurrencyPrices(response, pricePointId.Value);
        }
        catch (ApiException<CreateProductCurrencyPricesError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorArrayMapResponseModel(out var errors)
                ? DescribeErrorMap(errors)
                : null;
            throw BillingException.Typed(exception, detail, "create currency price");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadCurrencyPricesAsync(product.Id.Value, pricePointId.Value, currency, cancellationToken);
            if (settled is not null)
            {
                return settled;
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "create currency price");
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(
        int subscriptionId,
        string? dateText,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!TryParseDate(dateText, out var date))
        {
            throw new BillingException(400, "date must be a valid YYYY-MM-DD date.");
        }

        var (subscription, truncated) = await FindSubscriptionInListAsync(subscriptionId, cancellationToken);
        if (truncated)
        {
            throw new BillingException(409, "The subscription list was truncated before the subscription was found.");
        }

        if (subscription is null)
        {
            throw new BillingException(404, "The subscription was not found.");
        }

        var claimKey = $"nextbilling:{subscriptionId}:{date:yyyyMMdd}:{idempotencyKey}";
        if (!await _claims.TryClaimAsync(claimKey, "set next billing date", "staff", subscriptionId.ToString(CultureInfo.InvariantCulture), idempotencyKey, cancellationToken))
        {
            throw new BillingException(409, "This next billing date request is already being processed.");
        }

        var billingAt = new DateTimeOffset(date.AddHours(12), TimeSpan.Zero);

        try
        {
            var response = await _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription
                        {
                            NextBillingAt = billingAt,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            return MapSubscription(response.Subscription, requireBalance: false);
        }
        catch (ApiException<UpdateSubscriptionError> exception)
        {
            await _claims.ReleaseAsync(claimKey, cancellationToken);
            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "set next billing date");
        }
        catch (SdkException exception)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled is not null && DateMatches(settled, date))
            {
                return MapSubscription(settled, requireBalance: false);
            }

            await _claims.ReleaseAsync(claimKey, cancellationToken);
            throw BillingException.From(exception, "set next billing date");
        }
    }

    private async Task<(List<Product> Products, bool Complete)> ListAllProductsAsync(
        bool includeArchived,
        CancellationToken cancellationToken)
    {
        var products = new List<Product>();

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.Products.ListProducts(
                    new ListProductsRequest
                    {
                        Page = page,
                        PerPage = PerPage,
                        IncludeArchived = includeArchived,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (SdkException exception)
            {
                throw BillingException.From(exception, "list plans");
            }

            foreach (var item in response)
            {
                if (item.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (response.Count < PerPage)
            {
                return (products, true);
            }
        }

        return (products, false);
    }

    private async Task<ProductFamily> FindOrCreateFamilyAsync(CatalogBrand brand, CancellationToken cancellationToken)
    {
        var handle = $"brand-{brand.Id}";
        var existing = await TryFindFamilyAsync(handle, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var response = await _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily
                        {
                            Name = brand.Brand,
                            Handle = handle,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            if (response.ProductFamily?.Id is null)
            {
                throw new BillingException(422, "Maxio did not return a product family.");
            }

            return response.ProductFamily;
        }
        catch (ApiException<CreateProductFamilyError> exception)
        {
            var reread = await TryFindFamilyAsync(handle, cancellationToken);
            if (reread is not null)
            {
                return reread;
            }

            var detail = exception.Error.TryGetErrorListResponseModel(out var errors)
                ? BillingException.JoinErrors(errors.Errors)
                : null;
            throw BillingException.Typed(exception, detail, "create product family");
        }
        catch (SdkException exception)
        {
            var reread = await TryFindFamilyAsync(handle, cancellationToken);
            if (reread is not null)
            {
                return reread;
            }

            throw BillingException.From(exception, "create product family");
        }
    }

    private async Task<ProductFamily?> TryFindFamilyAsync(string handle, CancellationToken cancellationToken)
    {
        try
        {
            var families = await _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: cancellationToken);

            return families
                .Select(item => item.ProductFamily)
                .FirstOrDefault(family => string.Equals(family?.Handle, handle, StringComparison.Ordinal));
        }
        catch (SdkException)
        {
            return null;
        }
    }

    private async Task<Customer> ResolveCustomerAsync(string email, CancellationToken cancellationToken)
    {
        var existing = await TryReadCustomerAsync(email, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitName(email);

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = email,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            if (response.Customer is null)
            {
                throw new BillingException(422, "Maxio did not return a customer.");
            }

            return response.Customer;
        }
        catch (ApiException<CreateCustomerError> exception)
        {
            var reread = await TryReadCustomerAsync(email, cancellationToken);
            if (reread is not null)
            {
                return reread;
            }

            var detail = exception.Error.TryGetCustomerErrorResponseModel(out var errors)
                ? DescribeCustomerError(errors)
                : null;
            throw BillingException.Typed(exception, detail, "create customer");
        }
        catch (SdkException exception)
        {
            var reread = await TryReadCustomerAsync(email, cancellationToken);
            if (reread is not null)
            {
                return reread;
            }

            throw BillingException.From(exception, "create customer");
        }
    }

    private async Task<Customer?> TryReadCustomerAsync(string email, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = email },
                cancellationToken: cancellationToken);

            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    private async Task<Site> ReadSiteAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            return response.Site;
        }
        catch (SdkException exception)
        {
            throw BillingException.From(exception, "read site");
        }
    }

    private async Task<ProductPricePoint> ReadProductPricePointAsync(
        int productId,
        int pricePointId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = AnyOfProductId.Int(productId),
                    PricePointId = AnyOfPricePointId.Int(pricePointId),
                    CurrencyPrices = true,
                },
                cancellationToken: cancellationToken);

            return response.PricePoint;
        }
        catch (SdkException exception)
        {
            throw BillingException.From(exception, "read product price point");
        }
    }

    private async Task<CurrencyPricesDto?> TryReadCurrencyPricesAsync(
        int productId,
        int pricePointId,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var pricePoint = await ReadProductPricePointAsync(productId, pricePointId, cancellationToken);
            var match = pricePoint.CurrencyPrices?.FirstOrDefault(item =>
                string.Equals(item.Currency, currency, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                return null;
            }

            return new CurrencyPricesDto
            {
                ProductPricePointId = pricePointId,
                CurrencyPrices =
                [
                    new CurrencyPriceDto
                    {
                        Currency = match.Currency,
                        Price = match.Price,
                        Role = match.Role?.Value,
                        ProductPricePointId = match.ProductPricePointId,
                    },
                ],
            };
        }
        catch (SdkException)
        {
            return null;
        }
    }

    private async Task<Subscription> ReadSubscriptionRawAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);

            return response.Subscription
                ?? throw new BillingException(422, "Maxio did not return a subscription.");
        }
        catch (SdkException exception)
        {
            throw BillingException.From(exception, "read subscription");
        }
    }

    private async Task<Subscription?> TryReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);

            return response.Subscription;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    private async Task<Subscription?> TryFindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> exception)
        {
            if (exception.Error.TryGetNoContent(out _))
            {
                return null;
            }

            return null;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: cancellationToken);

            return response.Product;
        }
        catch (SdkException)
        {
            return null;
        }
    }

    private async Task<(Subscription? Subscription, bool Truncated)> FindSubscriptionInListAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<SubscriptionResponse> response;
            try
            {
                response = await _client.Subscriptions.ListSubscriptions(
                    new ListSubscriptionsRequest
                    {
                        Page = page,
                        PerPage = PerPage,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (SdkException exception)
            {
                throw BillingException.From(exception, "list subscriptions");
            }

            foreach (var item in response)
            {
                if (item.Subscription?.Id == subscriptionId)
                {
                    return (item.Subscription, false);
                }
            }

            if (response.Count < PerPage)
            {
                return (null, false);
            }
        }

        return (null, true);
    }

    private static void EnsureOwned(Subscription? subscription, string email)
    {
        if (subscription is null)
        {
            throw new BillingException(404, "The subscription was not found.");
        }

        var prefix = $"eshop:{email}:";
        if (string.IsNullOrWhiteSpace(subscription.Reference) ||
            !subscription.Reference.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new BillingException(404, "The subscription was not found.");
        }
    }

    private static SubscriptionDto MapSubscription(Subscription? subscription, bool requireBalance)
    {
        if (subscription is null)
        {
            throw new BillingException(422, "Maxio did not return a subscription.");
        }

        var balance = subscription.BalanceInCents;
        if (requireBalance && balance is null)
        {
            throw new BillingException(422, "Maxio did not return the subscription balance, so paid cannot be determined.");
        }

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State?.Value,
            Paid = balance is not null && balance.Value <= 0,
            BalanceInCents = balance,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod?.Value,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CanceledAt = subscription.CanceledAt,
            AutomaticallyResumeAt = subscription.AutomaticallyResumeAt,
        };
    }

    private static PlanDto MapPlan(Product? product, string? brand)
    {
        if (product is null)
        {
            throw new BillingException(422, "Maxio did not return a plan.");
        }

        return new PlanDto
        {
            Id = product.Id,
            Handle = product.Handle,
            Name = product.Name,
            PriceInCents = product.PriceInCents,
            Brand = brand,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            RequireCreditCard = product.RequireCreditCard,
        };
    }

    private static CurrencyPricesDto MapCurrencyPrices(CurrencyPricesResponse response, int pricePointId)
    {
        return new CurrencyPricesDto
        {
            ProductPricePointId = pricePointId,
            CurrencyPrices = response.CurrencyPrices
                .Select(item => new CurrencyPriceDto
                {
                    Currency = item.Currency,
                    Price = item.Price,
                    Role = item.Role?.Value,
                    ProductPricePointId = item.ProductPricePointId,
                })
                .ToList(),
        };
    }

    private async Task<CatalogBrand?> ResolveBrandAsync(
        CreatePlanRequest request,
        CancellationToken cancellationToken)
    {
        if (request.BrandId > 0)
        {
            return await _brands.GetByIdAsync(request.BrandId, cancellationToken);
        }

        if (request.Brand is not { } brand)
        {
            return null;
        }

        if (brand.ValueKind == JsonValueKind.Number && brand.TryGetInt32(out var brandId))
        {
            return await _brands.GetByIdAsync(brandId, cancellationToken);
        }

        if (brand.ValueKind == JsonValueKind.String)
        {
            var brandName = brand.GetString();
            var brands = await _brands.ListAsync(cancellationToken);
            return brands.FirstOrDefault(item =>
                string.Equals(item.Brand, brandName, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private static int ResolvePriceInCents(int priceInCents, decimal? monthlyPrice, decimal? price)
    {
        if (priceInCents != 0)
        {
            return priceInCents;
        }

        if (monthlyPrice.HasValue)
        {
            return (int)Math.Round(monthlyPrice.Value * 100m);
        }

        if (price.HasValue)
        {
            return (int)Math.Round(price.Value * 100m);
        }

        return 0;
    }

    private static string? ResolveBrand(
        Product product,
        IReadOnlyDictionary<string, string> brandMap)
    {
        var family = product.ProductFamily;
        if (family?.Handle is not null && brandMap.TryGetValue(family.Handle, out var brand))
        {
            return brand;
        }

        return family?.Name;
    }

    private static string? DescribeCancelError(CancelSubscriptionError error)
    {
        if (error.TryGetCancelSubscriptionErrorResponse(out var response))
        {
            if (response.TryGetErrorListResponseModel(out var errors))
            {
                return BillingException.JoinErrors(errors.Errors);
            }

            if (response.TryGetSingleErrorResponseModel(out var single))
            {
                return single.Error;
            }
        }

        return null;
    }

    private static string? DescribeCustomerError(CustomerErrorResponseModel model)
    {
        if (model.Errors is null)
        {
            return null;
        }

        if (model.Errors.TryGetListOfString(out var errors))
        {
            return BillingException.JoinErrors(errors);
        }

        if (model.Errors.TryGetCustomerError(out var customerError))
        {
            return customerError.Customer;
        }

        return null;
    }

    private static string? DescribeErrorMap(ErrorArrayMapResponseModel model)
    {
        if (model.Errors is null || model.Errors.Count == 0)
        {
            return null;
        }

        return string.Join("; ", model.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));
    }

    private static decimal ReadUsageQuantity(MaxioAdvancedBilling.Models.AnyOf.QuantityAllocationPreviewItem? quantity)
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
            decimal.TryParse(stringValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var decimalValue))
        {
            return decimalValue;
        }

        throw new BillingException(422, "Maxio returned a usage quantity that could not be read.");
    }

    private static (string FirstName, string LastName) SplitName(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);

        return parts.Length switch
        {
            0 => ("Shopper", "Shopper"),
            1 => (ToName(parts[0]), "Shopper"),
            _ => (ToName(parts[0]), ToName(parts[^1])),
        };
    }

    private static string ToName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Shopper";
        }

        return char.ToUpperInvariant(value[0]) + value[1..];
    }

    private static string BuildSubscriptionReference(string email) =>
        $"eshop:{email}:{Guid.NewGuid():N}";

    private static string BuildProductHandle(string name, int brandId)
    {
        var slug = new string(name
            .Trim()
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray())
            .Trim('-');

        if (slug.Length == 0)
        {
            slug = "plan";
        }

        if (slug.Length > 40)
        {
            slug = slug[..40].Trim('-');
        }

        return $"{slug}-{brandId}-{Guid.NewGuid():N}";
    }

    private static bool TryParseDate(string? value, out DateTime date)
    {
        return DateTime.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
    }

    private static bool DateMatches(Subscription subscription, DateTime date)
    {
        return subscription.CurrentPeriodEndsAt?.Date == date.Date ||
               subscription.NextAssessmentAt?.Date == date.Date;
    }
}
