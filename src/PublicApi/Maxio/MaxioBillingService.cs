using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The application boundary around the Maxio Advanced Billing SDK. It resolves the
/// signed-in shopper, enforces ownership, and turns SDK failures into caller-safe errors.
/// </summary>
public sealed class MaxioBillingService
{
    private const string SiteCacheKey = "maxio:site-profile";
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly BillingClaimStore _claims;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        UserManager<ApplicationUser> userManager,
        IRepository<CatalogBrand> brands,
        BillingClaimStore claims,
        IMemoryCache cache,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brands = brands;
        _claims = claims;
        _cache = cache;
        _logger = logger;
    }

    public async Task<PlanListResponse> ListPlansAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var (products, truncated) = await ListAllProductsAsync(cancellationToken);
        var plans = products.Select(MapPlan).ToList();
        return new PlanListResponse(Guid.NewGuid(), plans, truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        ClaimsPrincipal principal,
        string? planHandle,
        CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(principal, cancellationToken);
        var handle = planHandle?.Trim();
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }

        var plan = await FindPlanAsync(handle, cancellationToken);
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = ChooseCollectionMethod(site);
        var customer = await TryReadCustomerAsync(user.Id, cancellationToken);
        var reference = $"eshop:{user.Id}:{handle.ToLowerInvariant()}";

        var claim = await _claims.ClaimAsync(
            $"subscribe:{user.Id}:{handle.ToLowerInvariant()}",
            nameof(SubscribeAsync),
            user.Id,
            reference,
            cancellationToken);

        var subscription = new CreateSubscription
        {
            ProductHandle = plan.Handle,
            Reference = reference,
            PaymentCollectionMethod = collectionMethod
        };

        if (customer is not null)
        {
            subscription = subscription with { CustomerId = customer.Id };
        }
        else
        {
            var (firstName, lastName) = NamesFor(user);
            subscription = subscription with
            {
                CustomerAttributes = new CustomerAttributes
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = user.Email,
                    Reference = user.Id
                }
            };
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest { Subscription = subscription }
                },
                WriteOptions,
                cancellationToken);

            var created = response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");

            await _claims.CompleteAsync(claim, created.Id?.ToString(CultureInfo.InvariantCulture), cancellationToken);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for {UserId} on {PlanHandle}.",
                created.Id, user.Id, plan.Handle);

            return MapSubscription(created);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var found = await TryFindSubscriptionAsync(reference, cancellationToken);
            if (found is not null)
            {
                await _claims.CompleteAsync(claim, found.Id?.ToString(CultureInfo.InvariantCulture), cancellationToken);
                return MapSubscription(found);
            }

            throw new BillingException(503, "The subscription request could not be confirmed. It may still complete.");
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var (subscription, _) = await GetOwnedSubscriptionAsync(principal, subscriptionId, cancellationToken);
        if (subscription.BalanceInCents is null)
        {
            throw new BillingException(422, "Maxio did not return the subscription balance.");
        }

        return MapSubscription(subscription);
    }

    public async Task<SubscriptionDto> PauseAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var (subscription, user) = await GetOwnedSubscriptionAsync(principal, subscriptionId, cancellationToken);

        if (subscription.State == SubscriptionState.OnHold)
        {
            throw new BillingException(422, "The subscription is already paused.");
        }

        if (subscription.NextAssessmentAt is { } next && next <= DateTimeOffset.UtcNow.AddHours(24))
        {
            throw new BillingException(422, "A subscription cannot be paused within 24 hours of its next assessment.");
        }

        try
        {
            var response = await _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new PauseRequest()
                },
                WriteOptions,
                cancellationToken);

            var updated = response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");

            _logger.LogInformation("Paused Maxio subscription {SubscriptionId} for {UserId}.", subscriptionId, user.Id);
            return MapSubscription(updated);
        }
        catch (ApiException<PauseSubscriptionError> ex)
        {
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled?.State == SubscriptionState.OnHold)
            {
                return MapSubscription(settled);
            }

            throw new BillingException(503, "The pause request could not be confirmed. It may still complete.");
        }
    }

    public async Task<SubscriptionDto> ResumeAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var (subscription, user) = await GetOwnedSubscriptionAsync(principal, subscriptionId, cancellationToken);

        if (subscription.State != SubscriptionState.OnHold)
        {
            throw new BillingException(422, "Only a paused subscription can be resumed.");
        }

        try
        {
            var response = await _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                WriteOptions,
                cancellationToken);

            var updated = response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");

            _logger.LogInformation("Resumed Maxio subscription {SubscriptionId} for {UserId}.", subscriptionId, user.Id);
            return MapSubscription(updated);
        }
        catch (ApiException<ResumeSubscriptionError> ex)
        {
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled is not null && settled.State != SubscriptionState.OnHold)
            {
                return MapSubscription(settled);
            }

            throw new BillingException(503, "The resume request could not be confirmed. It may still complete.");
        }
    }

    public async Task<SubscriptionDto> CancelAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var (subscription, user) = await GetOwnedSubscriptionAsync(principal, subscriptionId, cancellationToken);

        if (subscription.State == SubscriptionState.Canceled)
        {
            throw new BillingException(422, "The subscription is already canceled.");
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
                            CancellationMessage = "Canceled by shopper."
                        }
                    }
                },
                WriteOptions,
                cancellationToken);

            var updated = response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");

            _logger.LogInformation("Canceled Maxio subscription {SubscriptionId} for {UserId}.", subscriptionId, user.Id);
            return MapSubscription(updated);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw FromCancel(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled is not null && (settled.State == SubscriptionState.Canceled || settled.CanceledAt is not null))
            {
                return MapSubscription(settled);
            }

            throw new BillingException(503, "The cancel request could not be confirmed. It may still complete.");
        }
    }

    public async Task<SubscriptionDto> RestartAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var (subscription, user) = await GetOwnedSubscriptionAsync(principal, subscriptionId, cancellationToken);

        if (subscription.State != SubscriptionState.Canceled)
        {
            throw new BillingException(422, "Only a canceled subscription can be restarted.");
        }

        try
        {
            var response = await _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                WriteOptions,
                cancellationToken);

            var updated = response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");

            _logger.LogInformation("Restarted Maxio subscription {SubscriptionId} for {UserId}.", subscriptionId, user.Id);
            return MapSubscription(updated);
        }
        catch (ApiException<ReactivateSubscriptionError> ex)
        {
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled is not null && settled.State != SubscriptionState.Canceled)
            {
                return MapSubscription(settled);
            }

            throw new BillingException(503, "The restart request could not be confirmed. It may still complete.");
        }
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        string? planHandle,
        CancellationToken cancellationToken)
    {
        var (subscription, user) = await GetOwnedSubscriptionAsync(principal, subscriptionId, cancellationToken);
        var handle = planHandle?.Trim();
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }

        var target = await FindPlanAsync(handle, cancellationToken);
        if (string.Equals(subscription.Product?.Handle, target.Handle, StringComparison.Ordinal))
        {
            throw new BillingException(422, "The subscription is already on that plan.");
        }

        var canMigrate = subscription.State == SubscriptionState.Active || subscription.State == SubscriptionState.Trialing;

        try
        {
            SubscriptionResponse response;

            if (canMigrate)
            {
                response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = target.Handle
                            }
                        }
                    },
                    WriteOptions,
                    cancellationToken);
            }
            else
            {
                response = await _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription
                            {
                                ProductHandle = target.Handle
                            }
                        }
                    },
                    WriteOptions,
                    cancellationToken);
            }

            var updated = response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");

            _logger.LogInformation("Switched Maxio subscription {SubscriptionId} for {UserId} to {PlanHandle}.",
                subscriptionId, user.Id, target.Handle);
            return MapSubscription(updated);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled is not null && string.Equals(settled.Product?.Handle, target.Handle, StringComparison.Ordinal))
            {
                return MapSubscription(settled);
            }

            throw new BillingException(503, "The plan change could not be confirmed. It may still complete.");
        }
    }

    public async Task<SubscriptionUsageResponse> GetUsageAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        string? date,
        CancellationToken cancellationToken)
    {
        var (_, _) = await GetOwnedSubscriptionAsync(principal, subscriptionId, cancellationToken);
        var day = ParseDateOnly(date);

        var (components, componentsTruncated) = await ListSubscriptionComponentsAsync(subscriptionId, cancellationToken);
        var results = new List<UsageComponentDto>();
        var truncated = componentsTruncated;

        foreach (var component in components)
        {
            if (component.Kind != ComponentKind.MeteredComponent || component.ArchivedAt is not null)
            {
                continue;
            }

            var componentId = component.ComponentId ?? component.Id;
            if (componentId is null)
            {
                continue;
            }

            var (total, count, usageTruncated) = await SumUsageForDayAsync(
                subscriptionId,
                componentId.Value,
                day,
                cancellationToken);

            truncated |= usageTruncated;
            results.Add(new UsageComponentDto(
                componentId,
                component.Name,
                component.UnitName,
                component.Kind?.Value,
                total,
                count));
        }

        return new SubscriptionUsageResponse(
            Guid.NewGuid(),
            subscriptionId,
            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            results,
            truncated);
    }

    public async Task<PlanDto> CreatePlanAsync(
        ClaimsPrincipal principal,
        CreatePlanRequest request,
        CancellationToken cancellationToken)
    {
        var admin = await ResolveUserAsync(principal, cancellationToken);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new BillingException(400, "A plan name is required.");
        }

        var priceInCents = ResolvePlanPrice(request);
        var brand = await ResolveBrandAsync(request, cancellationToken);
        var family = await ResolveOrCreateFamilyAsync(brand, admin.Id, cancellationToken);

        if (family.Id is null)
        {
            throw new BillingException(502, "Maxio returned a product family without an id.");
        }

        var slug = Slugify(request.Name);
        var handle = await ResolveUniquePlanHandleAsync(slug, cancellationToken);
        var claim = await _claims.ClaimAsync(
            $"admin-plan:{admin.Id}:{brand.Id}:{slug}:{priceInCents.ToString(CultureInfo.InvariantCulture)}",
            nameof(CreatePlanAsync),
            admin.Id,
            handle,
            cancellationToken);

        try
        {
            var response = await _client.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name.Trim(),
                            Description = string.IsNullOrWhiteSpace(request.Description) ? request.Name.Trim() : request.Description!.Trim(),
                            Handle = handle,
                            PriceInCents = priceInCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                },
                WriteOptions,
                cancellationToken);

            var product = response.Product
                ?? throw new BillingException(502, "Maxio returned no product.");

            await _claims.CompleteAsync(claim, product.Id?.ToString(CultureInfo.InvariantCulture), cancellationToken);
            _logger.LogInformation("Created Maxio plan {ProductId} ({Handle}) for admin {UserId}.", product.Id, product.Handle, admin.Id);
            return MapPlan(product);
        }
        catch (ApiException<CreateProductError> ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var existing = await TryReadProductByHandleAsync(handle, cancellationToken);
            if (existing is not null)
            {
                await _claims.CompleteAsync(claim, existing.Id?.ToString(CultureInfo.InvariantCulture), cancellationToken);
                return MapPlan(existing);
            }

            throw new BillingException(503, "The plan creation could not be confirmed. It may still complete.");
        }
    }

    public async Task<CurrencyPricesResponse> AddCurrencyPriceAsync(
        ClaimsPrincipal principal,
        int planId,
        CurrencyPriceRequest request,
        CancellationToken cancellationToken)
    {
        var admin = await ResolveUserAsync(principal, cancellationToken);

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            throw new BillingException(400, "A currency is required.");
        }

        var currency = request.Currency.Trim().ToUpperInvariant();
        var price = ResolveCurrencyPrice(request);
        var site = await GetSiteAsync(cancellationToken);
        var allowed = string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase)
            || (site.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) ?? false);
        if (!allowed)
        {
            throw new BillingException(422, $"The currency '{currency}' is not configured on the Maxio site.");
        }

        var product = await FindProductByIdAsync(planId, cancellationToken)
            ?? throw new BillingException(404, "Plan not found.");

        var pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
        if (pricePointId is null)
        {
            throw new BillingException(422, "The plan has no default price point.");
        }

        var pricePoint = await ReadProductPricePointAsync(product.Id!.Value, pricePointId.Value, cancellationToken);
        if (pricePoint.Type == PricePointType.Custom)
        {
            throw new BillingException(422, "A custom price point cannot be priced in another currency.");
        }

        var roles = new List<CurrencyPriceRole> { CurrencyPriceRole.Baseline };
        if (pricePoint.TrialPriceInCents is not null)
        {
            roles.Add(CurrencyPriceRole.Trial);
        }

        if (pricePoint.InitialChargeInCents is not null)
        {
            roles.Add(CurrencyPriceRole.Initial);
        }

        var existingCurrencies = pricePoint.CurrencyPrices?.Select(c => c.Currency).Where(c => c is not null).ToList() ?? new List<string?>();
        if (existingCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BillingException(409, $"The plan already has a {currency} price.");
        }

        var claim = await _claims.ClaimAsync(
            $"admin-currency:{admin.Id}:{planId}:{currency}",
            nameof(AddCurrencyPriceAsync),
            admin.Id,
            currency,
            cancellationToken);

        try
        {
            var response = await _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId.Value,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = roles.Select(role => new CreateProductCurrencyPrice
                        {
                            Currency = currency,
                            Price = price,
                            Role = role
                        }).ToList()
                    }
                },
                WriteOptions,
                cancellationToken);

            var prices = response.CurrencyPrices
                ?? throw new BillingException(502, "Maxio returned no currency prices.");

            await _claims.CompleteAsync(claim, currency, cancellationToken);
            _logger.LogInformation("Added {Currency} price to Maxio price point {PricePointId} for admin {UserId}.",
                currency, pricePointId, admin.Id);

            return new CurrencyPricesResponse(
                Guid.NewGuid(),
                planId,
                pricePointId,
                prices.Select(MapCurrencyPrice).ToList());
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorArrayMapResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var reread = await TryReadProductPricePointAsync(product.Id!.Value, pricePointId.Value, cancellationToken);
            var found = reread?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
            {
                await _claims.CompleteAsync(claim, currency, cancellationToken);
                return new CurrencyPricesResponse(Guid.NewGuid(), planId, pricePointId, new[] { MapCurrencyPrice(found) });
            }

            throw new BillingException(503, "The currency price request could not be confirmed. It may still complete.");
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        string? date,
        CancellationToken cancellationToken)
    {
        var admin = await ResolveUserAsync(principal, cancellationToken);
        var nextBillingAt = ParseDateTimeOffset(date);
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        if (nextBillingAt < today)
        {
            throw new BillingException(422, "The next billing date cannot be in the past.");
        }

        await ReadSubscriptionAsync(subscriptionId, cancellationToken);

        var claim = await _claims.ClaimAsync(
            $"admin-next-billing:{admin.Id}:{subscriptionId}:{nextBillingAt:O}",
            nameof(SetNextBillingDateAsync),
            admin.Id,
            subscriptionId.ToString(CultureInfo.InvariantCulture),
            cancellationToken);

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
                            NextBillingAt = nextBillingAt
                        }
                    }
                },
                WriteOptions,
                cancellationToken);

            var updated = response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");

            await _claims.CompleteAsync(claim, nextBillingAt.ToString("O", CultureInfo.InvariantCulture), cancellationToken);
            _logger.LogInformation("Set next billing date {NextBillingAt:O} on Maxio subscription {SubscriptionId} for admin {UserId}.",
                nextBillingAt, subscriptionId, admin.Id);
            return MapSubscription(updated);
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var settled = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (settled is not null && MatchesBillingDate(settled, nextBillingAt))
            {
                await _claims.CompleteAsync(claim, nextBillingAt.ToString("O", CultureInfo.InvariantCulture), cancellationToken);
                return MapSubscription(settled);
            }

            throw new BillingException(503, "The next billing date change could not be confirmed. It may still complete.");
        }
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BillingException(401, "The caller is not authenticated.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new BillingException(401, "The caller is not a known user.");
        }

        return user;
    }

    private async Task<(Subscription Subscription, ApplicationUser User)> GetOwnedSubscriptionAsync(
        ClaimsPrincipal principal,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(principal, cancellationToken);
        var subscription = await ReadSubscriptionAsync(subscriptionId, cancellationToken);

        if (subscription.Customer?.Reference is null
            || !string.Equals(subscription.Customer.Reference, user.Id, StringComparison.Ordinal))
        {
            throw new BillingException(404, "Subscription not found.");
        }

        return (subscription, user);
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);

            return response.Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new BillingException(404, "Subscription not found.");
            }

            throw FromRaw(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkException ex)
        {
            throw FromSdk(ex);
        }
    }

    private async Task<Subscription?> TryReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadSubscriptionAsync(subscriptionId, cancellationToken);
        }
        catch (BillingException)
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
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is ApiException or SdkException or ResponseDeserializationException)
        {
            return null;
        }
    }

    private async Task<Customer?> TryReadCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw FromRaw(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkException ex)
        {
            throw FromSdk(ex);
        }
    }

    private async Task<Site> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out Site? cached) && cached is not null)
        {
            return cached;
        }

        try
        {
            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            var site = response.Site
                ?? throw new BillingException(502, "Maxio returned no site profile.");
            _cache.Set(SiteCacheKey, site, TimeSpan.FromMinutes(10));
            return site;
        }
        catch (ApiException<RawError> ex)
        {
            throw FromRaw(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkException ex)
        {
            throw FromSdk(ex);
        }
    }

    private async Task<(IReadOnlyList<Product> Products, bool Truncated)> ListAllProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var page = 1;

        while (true)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.Products.ListProducts(
                    new ListProductsRequest
                    {
                        Page = page,
                        PerPage = PageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<RawError> ex)
            {
                throw FromRaw(ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw FromDeserialization(ex);
            }
            catch (SdkException ex)
            {
                throw FromSdk(ex);
            }

            foreach (var item in response)
            {
                if (item.Product is { ArchivedAt: null })
                {
                    products.Add(item.Product);
                }
            }

            if (response.Count < PageSize)
            {
                return (products, false);
            }

            if (++page > MaxPages)
            {
                return (products, true);
            }
        }
    }

    private async Task<Product> FindPlanAsync(string handle, CancellationToken cancellationToken)
    {
        var (products, truncated) = await ListAllProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (product is null)
        {
            throw new BillingException(422, truncated
                ? $"Unknown plan handle '{handle}'; the plan list was truncated."
                : $"Unknown plan handle '{handle}'.");
        }

        return product;
    }

    private async Task<Product?> FindProductByIdAsync(int productId, CancellationToken cancellationToken)
    {
        var (products, _) = await ListAllProductsAsync(cancellationToken);
        return products.FirstOrDefault(p => p.Id == productId);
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
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is ApiException or SdkException or ResponseDeserializationException)
        {
            return null;
        }
    }

    private async Task<(IReadOnlyList<SubscriptionComponent> Components, bool Truncated)> ListSubscriptionComponentsAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest
                {
                    SubscriptionId = subscriptionId,
                    InUse = false
                },
                cancellationToken: cancellationToken);

            var components = response
                .Where(r => r.Component is not null)
                .Select(r => r.Component!)
                .ToList();

            return (components, false);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromRaw(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkException ex)
        {
            throw FromSdk(ex);
        }
    }

    private async Task<(decimal Total, int Count, bool Truncated)> SumUsageForDayAsync(
        int subscriptionId,
        int componentId,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var page = 1;
        var count = 0;
        decimal total = 0;

        while (true)
        {
            IReadOnlyList<UsageResponse> response;
            try
            {
                response = await _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = subscriptionId,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<RawError> ex)
            {
                throw FromRaw(ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw FromDeserialization(ex);
            }
            catch (SdkException ex)
            {
                throw FromSdk(ex);
            }

            foreach (var item in response)
            {
                count++;
                total += ReadQuantity(item.Usage?.Quantity);
            }

            if (response.Count < PageSize)
            {
                return (total, count, false);
            }

            if (++page > MaxPages)
            {
                return (total, count, true);
            }
        }
    }

    private async Task<ProductFamily> ResolveOrCreateFamilyAsync(
        CatalogBrand brand,
        string adminId,
        CancellationToken cancellationToken)
    {
        var familyHandle = $"brand-{brand.Id}";
        var families = await ListProductFamiliesAsync(cancellationToken);
        var existing = families.FirstOrDefault(f => string.Equals(f.Handle, familyHandle, StringComparison.Ordinal));
        if (existing is not null)
        {
            return existing;
        }

        var claim = await _claims.ClaimAsync(
            $"admin-family:{brand.Id}",
            nameof(ResolveOrCreateFamilyAsync),
            adminId,
            familyHandle,
            cancellationToken);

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
                            Handle = familyHandle,
                            Description = brand.Brand
                        }
                    }
                },
                WriteOptions,
                cancellationToken);

            var family = response.ProductFamily
                ?? throw new BillingException(502, "Maxio returned no product family.");
            await _claims.CompleteAsync(claim, family.Id?.ToString(CultureInfo.InvariantCulture), cancellationToken);
            return family;
        }
        catch (ApiException<CreateProductFamilyError> ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            var reread = (await ListProductFamiliesAsync(cancellationToken))
                .FirstOrDefault(f => string.Equals(f.Handle, familyHandle, StringComparison.Ordinal));
            if (reread is not null)
            {
                return reread;
            }

            throw FromErrorList(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var errors) ? DescribeErrors(errors) : null, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            await _claims.ReleaseAsync(claim, cancellationToken);
            throw FromDeserialization(ex);
        }
        catch (SdkConnectionException)
        {
            var reread = (await ListProductFamiliesAsync(cancellationToken))
                .FirstOrDefault(f => string.Equals(f.Handle, familyHandle, StringComparison.Ordinal));
            if (reread is not null)
            {
                await _claims.CompleteAsync(claim, reread.Id?.ToString(CultureInfo.InvariantCulture), cancellationToken);
                return reread;
            }

            throw new BillingException(503, "The product family creation could not be confirmed. It may still complete.");
        }
    }

    private async Task<IReadOnlyList<ProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: cancellationToken);

            return response
                .Where(r => r.ProductFamily is not null)
                .Select(r => r.ProductFamily!)
                .ToList();
        }
        catch (ApiException<RawError> ex)
        {
            throw FromRaw(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkException ex)
        {
            throw FromSdk(ex);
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
                    ProductId = productId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true
                },
                cancellationToken: cancellationToken);

            return response.PricePoint
                ?? throw new BillingException(502, "Maxio returned no price point.");
        }
        catch (ApiException<RawError> ex)
        {
            throw FromRaw(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkException ex)
        {
            throw FromSdk(ex);
        }
    }

    private async Task<ProductPricePoint?> TryReadProductPricePointAsync(
        int productId,
        int pricePointId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadProductPricePointAsync(productId, pricePointId, cancellationToken);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<CatalogBrand> ResolveBrandAsync(CreatePlanRequest request, CancellationToken cancellationToken)
    {
        var brands = await _brands.ListAsync(cancellationToken);

        if (request.BrandId is not null)
        {
            var byId = brands.FirstOrDefault(b => b.Id == request.BrandId.Value);
            if (byId is null)
            {
                throw new BillingException(422, "Unknown brand.");
            }

            return byId;
        }

        if (!string.IsNullOrWhiteSpace(request.Brand))
        {
            var value = request.Brand.Trim();
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                var byId = brands.FirstOrDefault(b => b.Id == id);
                if (byId is not null)
                {
                    return byId;
                }
            }

            var byName = brands.FirstOrDefault(b => string.Equals(b.Brand, value, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        throw new BillingException(422, "A brand from the shop's catalog is required.");
    }

    private async Task<string> ResolveUniquePlanHandleAsync(string slug, CancellationToken cancellationToken)
    {
        var existing = await TryReadProductByHandleAsync(slug, cancellationToken);
        if (existing is null)
        {
            return slug;
        }

        return $"{slug}-{Guid.NewGuid():N}"[..Math.Min(slug.Length + 7, 64)];
    }

    private static long ResolvePlanPrice(CreatePlanRequest request)
    {
        if (request.PriceInCents is not null)
        {
            if (request.PriceInCents < 0)
            {
                throw new BillingException(422, "The plan price cannot be negative.");
            }

            return request.PriceInCents.Value;
        }

        if (request.MonthlyPrice is not null)
        {
            if (request.MonthlyPrice < 0)
            {
                throw new BillingException(422, "The plan price cannot be negative.");
            }

            return (long)Math.Round(request.MonthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);
        }

        if (request.Price is not null)
        {
            if (request.Price < 0)
            {
                throw new BillingException(422, "The plan price cannot be negative.");
            }

            var price = request.Price.Value;
            if (price != decimal.Truncate(price) || price < 100m)
            {
                return (long)Math.Round(price * 100m, MidpointRounding.AwayFromZero);
            }

            return (long)Math.Round(price, MidpointRounding.AwayFromZero);
        }

        throw new BillingException(400, "A monthly price is required.");
    }

    private static int ResolveCurrencyPrice(CurrencyPriceRequest request)
    {
        if (request.PriceInCents is not null)
        {
            return request.PriceInCents.Value;
        }

        if (request.Price is not null)
        {
            var price = request.Price.Value;
            if (price != decimal.Truncate(price))
            {
                return (int)Math.Round(price * 100m, MidpointRounding.AwayFromZero);
            }

            return (int)price;
        }

        if (request.Amount is not null)
        {
            return (int)Math.Round(request.Amount.Value * 100m, MidpointRounding.AwayFromZero);
        }

        throw new BillingException(400, "A price is required.");
    }

    private static CollectionMethod ChooseCollectionMethod(Site site)
    {
        if (site.RelationshipInvoicingEnabled == true)
        {
            return CollectionMethod.Remittance;
        }

        if (site.RelationshipInvoicingEnabled == false)
        {
            return CollectionMethod.Invoice;
        }

        if (string.Equals(site.DefaultPaymentCollectionMethod, "invoice", StringComparison.OrdinalIgnoreCase))
        {
            return CollectionMethod.Invoice;
        }

        if (string.Equals(site.DefaultPaymentCollectionMethod, "remittance", StringComparison.OrdinalIgnoreCase))
        {
            return CollectionMethod.Remittance;
        }

        throw new BillingException(422, "The Maxio site does not support card-less subscription billing.");
    }

    private static (string FirstName, string LastName) NamesFor(ApplicationUser user)
    {
        var email = user.Email ?? user.UserName ?? "shopper";
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? parts[^1] : first;
        return (first, last);
    }

    private static PlanDto MapPlan(Product product)
    {
        var familyHandle = product.ProductFamily?.Handle;
        int? brandId = null;
        if (familyHandle is not null && familyHandle.StartsWith("brand-", StringComparison.Ordinal)
            && int.TryParse(familyHandle["brand-".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            brandId = parsed;
        }

        return new PlanDto(
            product.Id,
            product.Name,
            product.Handle,
            product.PriceInCents,
            product.Interval,
            product.IntervalUnit?.Value,
            product.ProductFamily?.Id,
            product.ProductFamily?.Name,
            familyHandle,
            brandId,
            product.ArchivedAt is not null);
    }

    private static SubscriptionDto MapSubscription(Subscription subscription)
    {
        return new SubscriptionDto(
            Guid.NewGuid(),
            subscription.Id,
            subscription.State?.Value,
            subscription.Reference,
            subscription.BalanceInCents is null ? null : subscription.BalanceInCents <= 0,
            subscription.BalanceInCents,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CanceledAt,
            subscription.CancelAtEndOfPeriod,
            subscription.Product is null ? null : MapPlan(subscription.Product),
            subscription.Customer is null
                ? null
                : new CustomerDto(
                    subscription.Customer.Id,
                    subscription.Customer.Reference,
                    subscription.Customer.Email,
                    subscription.Customer.FirstName,
                    subscription.Customer.LastName));
    }

    private static CurrencyPriceDto MapCurrencyPrice(CurrencyPrice price)
    {
        return new CurrencyPriceDto(
            price.Id,
            price.Currency,
            price.Price,
            price.Role?.Value,
            price.ProductPricePointId);
    }

    private static decimal ReadQuantity(QuantityAllocationPreviewItem? quantity)
    {
        if (quantity is null)
        {
            return 0;
        }

        if (quantity.TryGetInt(out var integer))
        {
            return integer;
        }

        if (quantity.TryGetString(out var text)
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static bool MatchesBillingDate(Subscription subscription, DateTimeOffset expected)
    {
        static bool SameDate(DateTimeOffset? actual, DateTimeOffset expected)
            => actual is not null && actual.Value.UtcDateTime.Date == expected.UtcDateTime.Date;

        return SameDate(subscription.CurrentPeriodEndsAt, expected)
            || SameDate(subscription.NextAssessmentAt, expected);
    }

    private static DateOnly ParseDateOnly(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new BillingException(400, "A date in YYYY-MM-DD format is required.");
        }

        return date;
    }

    private static DateTimeOffset ParseDateTimeOffset(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new BillingException(400, "A date is required.");
        }

        if (DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dateTime))
        {
            return dateTime;
        }

        throw new BillingException(400, "A valid date is required.");
    }

    private static string Slugify(string value)
    {
        var lower = value.Trim().ToLowerInvariant();
        var slug = Regex.Replace(lower, "[^a-z0-9]+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "plan" : slug;
    }

    private static int MapStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is 401 or 403)
        {
            return 502;
        }

        if (code == 429)
        {
            return 503;
        }

        if (code >= 500)
        {
            return 502;
        }

        return code is >= 400 and < 500 ? code : 502;
    }

    private static BillingException FromRaw(ApiException<RawError> ex)
        => new(MapStatus(ex.StatusCode), DescribeRaw(ex.Error));

    private static BillingException FromErrorList(HttpStatusCode statusCode, string? message, ApiError error)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            return new BillingException(MapStatus(statusCode), message!);
        }

        return error.TryGetRawError(out var raw)
            ? new BillingException(MapStatus(statusCode), DescribeRaw(raw))
            : new BillingException(MapStatus(statusCode), $"Maxio rejected the request ({(int)statusCode}).");
    }

    private static BillingException FromCancel(ApiException<CancelSubscriptionError> ex)
    {
        if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var response))
        {
            if (response.TryGetErrorListResponseModel(out var errors))
            {
                return new BillingException(MapStatus(ex.StatusCode), DescribeErrors(errors));
            }

            if (response.TryGetSingleErrorResponseModel(out var single))
            {
                return new BillingException(MapStatus(ex.StatusCode), single.Error);
            }
        }

        if (ex.Error.TryGetNoContent(out _))
        {
            return new BillingException(404, "Subscription not found.");
        }

        return ex.Error.TryGetRawError(out var raw)
            ? new BillingException(MapStatus(ex.StatusCode), DescribeRaw(raw))
            : new BillingException(MapStatus(ex.StatusCode), "Maxio rejected the cancellation.");
    }

    private static BillingException FromDeserialization(ResponseDeserializationException ex)
    {
        var code = (int)ex.StatusCode;
        if (code is >= 200 and < 300)
        {
            return new BillingException(502, "Maxio returned a response that could not be processed.");
        }

        return new BillingException(MapStatus(ex.StatusCode), "Maxio rejected the request and returned an unreadable error response.");
    }

    private static BillingException FromSdk(SdkException ex)
    {
        return ex switch
        {
            SdkTimeoutException => new BillingException(504, "Maxio did not respond in time."),
            SdkConnectionException => new BillingException(502, "Maxio could not be reached."),
            AuthSchemeException => new BillingException(502, "Maxio credentials are not configured correctly."),
            _ => new BillingException(502, "The Maxio request failed.")
        };
    }

    private static string DescribeErrors(ErrorListResponseModel errors)
        => errors.Errors.Count == 0 ? "Maxio rejected the request." : string.Join("; ", errors.Errors);

    private static string DescribeErrors(ErrorArrayMapResponseModel errors)
    {
        if (errors.Errors is null || errors.Errors.Count == 0)
        {
            return "Maxio rejected the request.";
        }

        return string.Join("; ", errors.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));
    }

    private static string DescribeRaw(RawError raw)
    {
        var text = raw.ReadAsString();
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.TryGetProperty("errors", out var errors))
                {
                    if (errors.ValueKind == JsonValueKind.Array)
                    {
                        var parts = errors.EnumerateArray()
                            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString())
                            .Where(item => !string.IsNullOrWhiteSpace(item))
                            .ToList();
                        if (parts.Count > 0)
                        {
                            return string.Join("; ", parts!);
                        }
                    }
                    else if (errors.ValueKind == JsonValueKind.Object)
                    {
                        return string.Join("; ", errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
                    }
                }

                if (root.TryGetProperty("error", out var single) && single.ValueKind == JsonValueKind.String)
                {
                    return single.GetString() ?? "Maxio rejected the request.";
                }
            }
            catch (JsonException)
            {
                // Fall through to the raw text below.
            }

            return text.Length <= 500 ? text : text[..500];
        }

        return "Maxio rejected the request.";
    }
}
