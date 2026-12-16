using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public class MaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 100;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _logger = logger;
    }

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var cts = StartBudget(cancellationToken);
        var (products, partial) = await LoadOfferedPlansAsync(cts.Token);

        var response = new ListPlansResponse { Partial = partial };
        response.Plans.AddRange(products.Select(ToPlanDto));
        return response;
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string username,
        SubscribeRequest request,
        CancellationToken cancellationToken)
    {
        var planHandle = request.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }

        using var cts = StartBudget(cancellationToken);

        var (plans, partial) = await LoadOfferedPlansAsync(cts.Token);
        var plan = plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan?.Handle is null)
        {
            throw new BillingException(
                partial ? 503 : 400,
                partial
                    ? "The plan catalog is too large to validate the requested handle; try again later."
                    : $"Plan '{planHandle}' is not offered.");
        }

        var token = NormalizeToken(request.IdempotencyToken);
        var reference = BuildReference(username, token);
        var customer = await ResolveCustomerAsync(
            username,
            request.FirstName,
            request.LastName,
            cts.Token);

        await ClaimAsync("CreateSubscription", username, token, cts.Token);

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customer.Id,
                            ProductHandle = plan.Handle,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                cancellationToken: cts.Token);

            var subscription = response.Subscription
                ?? throw new BillingException(502, "Maxio did not return the created subscription.");

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for {CustomerReference} on plan {PlanHandle}.",
                subscription.Id,
                reference,
                plan.Handle);

            return ToDto(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            await ReleaseClaimAsync("CreateSubscription", username, token);
            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("subscribe", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("CreateSubscription", username, token);
            throw Fail("subscribe", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileCreatedSubscriptionAsync(username, reference, cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("CreateSubscription", username, token);
            throw new BillingException(502, "subscribe: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(
        string username,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        using var cts = StartBudget(cancellationToken);
        var subscription = await AssertOwnedAsync(username, subscriptionId, cts.Token);
        return ToPaidDto(subscription);
    }

    public async Task<SubscriptionDto> PauseAsync(
        string username,
        int subscriptionId,
        string? idempotencyToken,
        CancellationToken cancellationToken)
    {
        using var cts = StartBudget(cancellationToken);
        await AssertOwnedAsync(username, subscriptionId, cts.Token);

        var token = NormalizeToken(idempotencyToken);
        await ClaimAsync("PauseSubscription", username, token, cts.Token);

        try
        {
            var response = await _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cts.Token);

            var subscription = response.Subscription
                ?? throw new BillingException(502, "Maxio did not return the paused subscription.");

            _logger.LogInformation("Paused Maxio subscription {SubscriptionId}.", subscriptionId);
            return ToDto(subscription);
        }
        catch (ApiException<PauseSubscriptionError> ex)
        {
            await ReleaseClaimAsync("PauseSubscription", username, token);
            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("pause subscription", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("PauseSubscription", username, token);
            throw Fail("pause subscription", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileStateAsync(
                username,
                subscriptionId,
                subscription => subscription.State == SubscriptionState.OnHold,
                "pause",
                cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("PauseSubscription", username, token);
            throw new BillingException(502, "pause subscription: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<SubscriptionDto> ResumeAsync(
        string username,
        int subscriptionId,
        string? idempotencyToken,
        CancellationToken cancellationToken)
    {
        using var cts = StartBudget(cancellationToken);
        await AssertOwnedAsync(username, subscriptionId, cts.Token);

        var token = NormalizeToken(idempotencyToken);
        await ClaimAsync("ResumeSubscription", username, token, cts.Token);

        try
        {
            var response = await _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cts.Token);

            var subscription = response.Subscription
                ?? throw new BillingException(502, "Maxio did not return the resumed subscription.");

            _logger.LogInformation("Resumed Maxio subscription {SubscriptionId}.", subscriptionId);
            return ToDto(subscription);
        }
        catch (ApiException<ResumeSubscriptionError> ex)
        {
            await ReleaseClaimAsync("ResumeSubscription", username, token);
            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("resume subscription", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("ResumeSubscription", username, token);
            throw Fail("resume subscription", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileStateAsync(
                username,
                subscriptionId,
                subscription => subscription.State == SubscriptionState.Active ||
                                subscription.State == SubscriptionState.Trialing,
                "resume",
                cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("ResumeSubscription", username, token);
            throw new BillingException(502, "resume subscription: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<SubscriptionDto> CancelAsync(
        string username,
        int subscriptionId,
        string? idempotencyToken,
        CancellationToken cancellationToken)
    {
        using var cts = StartBudget(cancellationToken);
        await AssertOwnedAsync(username, subscriptionId, cts.Token);

        var token = NormalizeToken(idempotencyToken);
        await ClaimAsync("CancelSubscription", username, token, cts.Token);

        try
        {
            var response = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new CancellationRequest
                    {
                        Subscription = new CancellationOptions()
                    }
                },
                cancellationToken: cts.Token);

            var subscription = response.Subscription
                ?? throw new BillingException(502, "Maxio did not return the canceled subscription.");

            _logger.LogInformation("Canceled Maxio subscription {SubscriptionId}.", subscriptionId);
            return ToDto(subscription);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            await ReleaseClaimAsync("CancelSubscription", username, token);
            var reason = ex.Error.TryGetCancelSubscriptionErrorResponse(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("cancel subscription", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("CancelSubscription", username, token);
            throw Fail("cancel subscription", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileStateAsync(
                username,
                subscriptionId,
                subscription => subscription.State == SubscriptionState.Canceled,
                "cancel",
                cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("CancelSubscription", username, token);
            throw new BillingException(502, "cancel subscription: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<SubscriptionDto> RestartAsync(
        string username,
        int subscriptionId,
        string? idempotencyToken,
        CancellationToken cancellationToken)
    {
        using var cts = StartBudget(cancellationToken);
        await AssertOwnedAsync(username, subscriptionId, cts.Token);

        var token = NormalizeToken(idempotencyToken);
        await ClaimAsync("ReactivateSubscription", username, token, cts.Token);

        try
        {
            var response = await _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                cancellationToken: cts.Token);

            var subscription = response.Subscription
                ?? throw new BillingException(502, "Maxio did not return the restarted subscription.");

            _logger.LogInformation("Restarted Maxio subscription {SubscriptionId}.", subscriptionId);
            return ToDto(subscription);
        }
        catch (ApiException<ReactivateSubscriptionError> ex)
        {
            await ReleaseClaimAsync("ReactivateSubscription", username, token);
            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("restart subscription", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("ReactivateSubscription", username, token);
            throw Fail("restart subscription", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileStateAsync(
                username,
                subscriptionId,
                subscription => subscription.State == SubscriptionState.Active ||
                                subscription.State == SubscriptionState.Trialing,
                "restart",
                cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("ReactivateSubscription", username, token);
            throw new BillingException(502, "restart subscription: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(
        string username,
        int subscriptionId,
        SwitchPlanRequest request,
        CancellationToken cancellationToken)
    {
        var planHandle = request.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }

        using var cts = StartBudget(cancellationToken);
        await AssertOwnedAsync(username, subscriptionId, cts.Token);

        var (plans, partial) = await LoadOfferedPlansAsync(cts.Token);
        var plan = plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan?.Handle is null)
        {
            throw new BillingException(
                partial ? 503 : 400,
                partial
                    ? "The plan catalog is too large to validate the requested handle; try again later."
                    : $"Plan '{planHandle}' is not offered.");
        }

        var token = NormalizeToken(request.IdempotencyToken);
        await ClaimAsync("SwitchPlan", username, token, cts.Token);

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
                            ProductHandle = plan.Handle
                        }
                    }
                },
                cancellationToken: cts.Token);

            var subscription = response.Subscription
                ?? throw new BillingException(502, "Maxio did not return the switched subscription.");

            _logger.LogInformation(
                "Switched Maxio subscription {SubscriptionId} to plan {PlanHandle}.",
                subscriptionId,
                plan.Handle);

            return ToDto(subscription);
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            await ReleaseClaimAsync("SwitchPlan", username, token);
            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("switch plan", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("SwitchPlan", username, token);
            throw Fail("switch plan", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileProductChangeAsync(
                username,
                subscriptionId,
                plan.Handle,
                cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("SwitchPlan", username, token);
            throw new BillingException(502, "switch plan: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<UsageDayDto> GetUsageAsync(
        string username,
        int subscriptionId,
        string? dateText,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dateText) ||
            !DateTimeOffset.TryParse(
                dateText.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            throw new BillingException(400, "A valid usage date (YYYY-MM-DD) is required.");
        }

        var day = new DateTimeOffset(parsed.Year, parsed.Month, parsed.Day, 0, 0, 0, TimeSpan.Zero);

        using var cts = StartBudget(cancellationToken);
        await AssertOwnedAsync(username, subscriptionId, cts.Token);

        var components = await ReadAsync(
            "list subscription components",
            token => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest
                {
                    SubscriptionId = subscriptionId
                },
                cancellationToken: token),
            cts.Token);

        var metered = components
            .Select(item => item.Component)
            .Where(component => component is not null &&
                                component.Kind == ComponentKind.MeteredComponent &&
                                component.ArchivedAt is null &&
                                component.ComponentId.HasValue)
            .ToList();

        var result = new UsageDayDto
        {
            Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };

        foreach (var component in metered)
        {
            decimal componentTotal = 0m;
            var partial = false;
            var page = 1;

            while (page <= MaxPages)
            {
                var usages = await ReadAsync(
                    "list usages",
                    token => _client.SubscriptionComponents.ListUsages(
                        new ListUsagesRequest
                        {
                            SubscriptionIdOrReference = subscriptionId,
                            ComponentId = component!.ComponentId!.Value,
                            SinceDate = day,
                            UntilDate = day.AddDays(1),
                            Page = page,
                            PerPage = PerPage
                        },
                        cancellationToken: token),
                    cts.Token);

                foreach (var usage in usages)
                {
                    componentTotal += QuantityOf(usage.Usage?.Quantity);
                }

                if (usages.Count < PerPage)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    partial = true;
                    break;
                }

                page++;
            }

            result.Components.Add(new UsageComponentDto
            {
                ComponentId = component!.ComponentId,
                ComponentHandle = component.ComponentHandle,
                Name = component.Name,
                Quantity = componentTotal
            });

            result.TotalQuantity += componentTotal;
            result.Partial |= partial;
        }

        return result;
    }

    public async Task<PlanDto> CreatePlanAsync(
        string username,
        CreatePlanRequest request,
        CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(400, "A plan name is required.");
        }

        var priceInCents = request.ResolvePriceInCents();
        if (priceInCents is null || priceInCents < 0)
        {
            throw new BillingException(400, "A non-negative monthly price is required.");
        }

        var brandId = request.ResolveBrandId();
        if (brandId is null)
        {
            throw new BillingException(400, "A catalog brand id is required.");
        }

        using var cts = StartBudget(cancellationToken);

        var brand = await _db.CatalogBrands.FindAsync(new object[] { brandId.Value }, cts.Token);
        if (brand is null)
        {
            throw new BillingException(400, $"Catalog brand {brandId.Value} was not found.");
        }

        var token = NormalizeToken(request.IdempotencyToken);
        await ClaimAsync("CreatePlan", username, token, cts.Token);

        var handle = string.IsNullOrWhiteSpace(request.Handle)
            ? $"{Slug(name)}-{ShortToken(token)}"
            : request.Handle!.Trim();

        try
        {
            var family = await ResolveBrandFamilyAsync(brand, cts.Token);

            var response = await _client.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = string.IsNullOrWhiteSpace(request.Description)
                                ? name
                                : request.Description!.Trim(),
                            PriceInCents = priceInCents.Value,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false
                        }
                    }
                },
                cancellationToken: cts.Token);

            var product = response.Product
                ?? throw new BillingException(502, "Maxio did not return the created plan.");

            _logger.LogInformation("Created Maxio plan {PlanHandle} in family {FamilyHandle}.", handle, family.Handle);
            return ToPlanDto(product);
        }
        catch (ApiException<CreateProductError> ex)
        {
            await ReleaseClaimAsync("CreatePlan", username, token);
            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("create plan", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("CreatePlan", username, token);
            throw Fail("create plan", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileCreatedPlanAsync(handle, cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("CreatePlan", username, token);
            throw new BillingException(502, "create plan: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<List<CurrencyPriceDto>> CreateCurrencyPriceAsync(
        string username,
        int planId,
        CreateCurrencyPriceRequest request,
        CancellationToken cancellationToken)
    {
        var currency = request.ResolveCurrency()?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new BillingException(400, "A currency is required.");
        }

        var price = request.ResolvePrice();
        if (price is null)
        {
            throw new BillingException(400, "A price is required.");
        }

        using var cts = StartBudget(cancellationToken);

        var productResponse = await ReadAsync(
            "read plan",
            token => _client.Products.ReadProduct(
                new ReadProductRequest { ProductId = planId },
                cancellationToken: token),
            cts.Token);

        var product = productResponse.Product
            ?? throw new BillingException(404, $"Plan {planId} was not found.");

        var pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
        if (pricePointId is null)
        {
            throw new BillingException(400, $"Plan {planId} has no price point to price in another currency.");
        }

        var idempotencyToken = NormalizeToken(request.IdempotencyToken);
        await ClaimAsync("CreateCurrencyPrice", username, idempotencyToken, cts.Token);

        try
        {
            var response = await _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId.Value,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new()
                            {
                                Currency = currency,
                                Price = price.Value,
                                Role = CurrencyPriceRole.Baseline
                            }
                        }
                    }
                },
                cancellationToken: cts.Token);

            _logger.LogInformation(
                "Created {Currency} price for Maxio plan {PlanId} at price point {PricePointId}.",
                currency,
                planId,
                pricePointId);

            return response.CurrencyPrices.Select(ToCurrencyPriceDto).ToList();
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex)
        {
            await ReleaseClaimAsync("CreateCurrencyPrice", username, idempotencyToken);
            var reason = ex.Error.TryGetErrorArrayMapResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("create currency price", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("CreateCurrencyPrice", username, idempotencyToken);
            throw Fail("create currency price", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileCurrencyPriceAsync(
                planId,
                pricePointId.Value,
                currency,
                cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("CreateCurrencyPrice", username, idempotencyToken);
            throw new BillingException(502, "create currency price: Maxio credentials are missing or rejected.");
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(
        string username,
        int subscriptionId,
        SetNextBillingDateRequest request,
        CancellationToken cancellationToken)
    {
        var dateText = request.ResolveDate();
        if (string.IsNullOrWhiteSpace(dateText) ||
            !DateTimeOffset.TryParse(
                dateText.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            throw new BillingException(400, "A valid next billing date (YYYY-MM-DD) is required.");
        }

        var nextBillingDate = new DateTimeOffset(parsed.Year, parsed.Month, parsed.Day, 0, 0, 0, TimeSpan.Zero);

        using var cts = StartBudget(cancellationToken);
        await ReadSubscriptionRawAsync(subscriptionId, cts.Token);

        var token = NormalizeToken(request.IdempotencyToken);
        await ClaimAsync("SetNextBillingDate", username, token, cts.Token);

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
                            NextBillingAt = nextBillingDate
                        }
                    }
                },
                cancellationToken: cts.Token);

            var subscription = response.Subscription
                ?? throw new BillingException(502, "Maxio did not return the updated subscription.");

            _logger.LogInformation(
                "Set next billing date for Maxio subscription {SubscriptionId} to {NextBillingDate}.",
                subscriptionId,
                nextBillingDate);

            return ToDto(subscription);
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            await ReleaseClaimAsync("SetNextBillingDate", username, token);
            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("set next billing date", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync("SetNextBillingDate", username, token);
            throw Fail("set next billing date", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkConnectionException)
        {
            return await ReconcileNextBillingDateAsync(
                subscriptionId,
                nextBillingDate,
                cts.Token);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync("SetNextBillingDate", username, token);
            throw new BillingException(502, "set next billing date: Maxio credentials are missing or rejected.");
        }
    }

    private async Task<(List<Product> Products, bool Partial)> LoadOfferedPlansAsync(
        CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var partial = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await ReadAsync(
                "list plans",
                token => _client.Products.ListProducts(
                    new ListProductsRequest
                    {
                        Page = page,
                        PerPage = PerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: token),
                cancellationToken);

            foreach (var item in batch)
            {
                var product = item.Product;
                if (product is not null && product.ArchivedAt is null)
                {
                    products.Add(product);
                }
            }

            if (batch.Count < PerPage)
            {
                return (products, false);
            }

            if (page == MaxPages)
            {
                partial = true;
            }
        }

        return (products, partial);
    }

    private async Task<Customer> ResolveCustomerAsync(
        string username,
        string? firstName,
        string? lastName,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username },
                cancellationToken: cancellationToken);

            if (existing.Customer?.Id is not null)
            {
                return existing.Customer;
            }
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
        catch (ApiException<RawError> ex)
        {
            throw Fail("read customer", ex.StatusCode, ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw Fail("read customer", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, $"read customer: Maxio did not respond within {ex.Timeout}.");
        }
        catch (SdkConnectionException)
        {
            throw new BillingException(502, "read customer: Maxio could not be reached.");
        }
        catch (AuthSchemeException)
        {
            throw new BillingException(502, "read customer: Maxio credentials are missing or rejected.");
        }

        var localPart = username.Contains('@')
            ? username[..username.IndexOf('@')]
            : username;

        var resolvedFirstName = string.IsNullOrWhiteSpace(firstName)
            ? (string.IsNullOrWhiteSpace(localPart) ? username : localPart)
            : firstName!.Trim();

        var resolvedLastName = string.IsNullOrWhiteSpace(lastName)
            ? "Customer"
            : lastName!.Trim();

        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = resolvedFirstName,
                            LastName = resolvedLastName,
                            Email = username,
                            Reference = username
                        }
                    }
                },
                cancellationToken: cancellationToken);

            if (created.Customer?.Id is not null)
            {
                return created.Customer;
            }

            throw new BillingException(502, "Maxio did not return the created customer.");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var reason = ex.Error.TryGetCustomerErrorResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("create customer", ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            throw Fail("create customer", ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, $"create customer: Maxio did not respond within {ex.Timeout}.");
        }
        catch (SdkConnectionException)
        {
            throw new BillingException(502, "create customer: Maxio could not be reached.");
        }
        catch (AuthSchemeException)
        {
            throw new BillingException(502, "create customer: Maxio credentials are missing or rejected.");
        }
    }

    private async Task<ProductFamily> ResolveBrandFamilyAsync(
        CatalogBrand brand,
        CancellationToken cancellationToken)
    {
        var familyHandle = $"brand-{brand.Id}-{Slug(brand.Brand)}";
        var families = await ReadAsync(
            "list product families",
            token => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: token),
            cancellationToken);

        var existing = families
            .Select(item => item.ProductFamily)
            .FirstOrDefault(family => family is not null &&
                                      string.Equals(family.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _client.ProductFamilies.CreateProductFamily(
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
                cancellationToken: cancellationToken);

            if (created.ProductFamily?.Id is not null)
            {
                return created.ProductFamily;
            }

            throw new BillingException(502, "Maxio did not return the created product family.");
        }
        catch (ApiException<CreateProductFamilyError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var retried = await ReadAsync(
                    "list product families",
                    token => _client.ProductFamilies.ListProductFamilies(
                        new ListProductFamiliesRequest(),
                        cancellationToken: token),
                    cancellationToken);

                var found = retried
                    .Select(item => item.ProductFamily)
                    .FirstOrDefault(family => family is not null &&
                                              string.Equals(family.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

                if (found is not null)
                {
                    return found;
                }
            }

            var reason = ex.Error.TryGetErrorListResponseModel(out var body)
                ? Describe(body)
                : RawReason(ex);
            throw Fail("create product family", ex.StatusCode, reason);
        }
        catch (SdkConnectionException)
        {
            var retried = await ReadAsync(
                "list product families",
                token => _client.ProductFamilies.ListProductFamilies(
                    new ListProductFamiliesRequest(),
                    cancellationToken: token),
                cancellationToken);

            var found = retried
                .Select(item => item.ProductFamily)
                .FirstOrDefault(family => family is not null &&
                                          string.Equals(family.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

            if (found is not null)
            {
                return found;
            }

            throw new BillingException(
                502,
                "create product family: Maxio did not confirm the product family; the outcome is unknown.");
        }
    }

    private async Task<Subscription> AssertOwnedAsync(
        string username,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
        if (!IsOwnedBy(subscription, username))
        {
            throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
        }

        return subscription;
    }

    private async Task<Subscription> ReadSubscriptionRawAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var response = await ReadAsync(
            "read subscription",
            token => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: token),
            cancellationToken);

        return response.Subscription
            ?? throw new BillingException(502, "Maxio did not return the subscription.");
    }

    private async Task<SubscriptionDto> ReconcileCreatedSubscriptionAsync(
        string username,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);

            if (response.Subscription is not null && IsOwnedBy(response.Subscription, username))
            {
                return ToDto(response.Subscription);
            }
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
        catch (BillingException)
        {
        }
        catch (SdkException)
        {
        }

        throw new BillingException(
            502,
            "subscribe: Maxio did not confirm the subscription; the outcome is unknown.");
    }

    private async Task<SubscriptionDto> ReconcileStateAsync(
        string username,
        int subscriptionId,
        Func<Subscription, bool> predicate,
        string operation,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await AssertOwnedAsync(username, subscriptionId, cancellationToken);
            if (predicate(subscription))
            {
                return ToDto(subscription);
            }
        }
        catch (BillingException)
        {
        }
        catch (SdkException)
        {
        }

        throw new BillingException(
            502,
            $"{operation}: Maxio did not confirm the subscription change; the outcome is unknown.");
    }

    private async Task<SubscriptionDto> ReconcileProductChangeAsync(
        string username,
        int subscriptionId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await AssertOwnedAsync(username, subscriptionId, cancellationToken);
            if (string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            {
                return ToDto(subscription);
            }
        }
        catch (BillingException)
        {
        }
        catch (SdkException)
        {
        }

        throw new BillingException(
            502,
            "switch plan: Maxio did not confirm the plan change; the outcome is unknown.");
    }

    private async Task<PlanDto> ReconcileCreatedPlanAsync(
        string handle,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: cancellationToken);

            if (response.Product is not null)
            {
                return ToPlanDto(response.Product);
            }
        }
        catch (ApiException<RawError>)
        {
        }
        catch (SdkException)
        {
        }

        throw new BillingException(
            502,
            "create plan: Maxio did not confirm the plan; the outcome is unknown.");
    }

    private async Task<List<CurrencyPriceDto>> ReconcileCurrencyPriceAsync(
        int planId,
        int pricePointId,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true
                },
                cancellationToken: cancellationToken);

            var prices = response.PricePoint?.CurrencyPrices;
            if (prices is not null)
            {
                var matching = prices
                    .Where(price => string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    .Select(ToCurrencyPriceDto)
                    .ToList();

                if (matching.Count > 0)
                {
                    return matching;
                }
            }
        }
        catch (ApiException<RawError>)
        {
        }
        catch (SdkException)
        {
        }

        throw new BillingException(
            502,
            "create currency price: Maxio did not confirm the currency price; the outcome is unknown.");
    }

    private async Task<SubscriptionDto> ReconcileNextBillingDateAsync(
        int subscriptionId,
        DateTimeOffset nextBillingDate,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await ReadSubscriptionRawAsync(subscriptionId, cancellationToken);
            if (subscription.CurrentPeriodEndsAt is not null &&
                subscription.CurrentPeriodEndsAt.Value.Date == nextBillingDate.Date)
            {
                return ToDto(subscription);
            }
        }
        catch (BillingException)
        {
        }
        catch (SdkException)
        {
        }

        throw new BillingException(
            502,
            "set next billing date: Maxio did not confirm the billing date; the outcome is unknown.");
    }

    private async Task ClaimAsync(
        string operation,
        string callerKey,
        string requestToken,
        CancellationToken cancellationToken)
    {
        var claim = new BillingOperationClaim
        {
            Operation = operation,
            CallerKey = callerKey,
            RequestToken = requestToken,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.BillingOperationClaims.Add(claim);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "This request was already submitted.");
        }
    }

    private async Task ReleaseClaimAsync(string operation, string callerKey, string requestToken)
    {
        try
        {
            var claim = await _db.BillingOperationClaims
                .FirstOrDefaultAsync(
                    item => item.Operation == operation &&
                            item.CallerKey == callerKey &&
                            item.RequestToken == requestToken);

            if (claim is not null)
            {
                _db.BillingOperationClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing operation claim {Operation}/{CallerKey}.", operation, callerKey);
        }
    }

    private async Task<T> ReadAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            throw Fail(operation, ex.StatusCode, ex.Error.ReadAsString());
        }
        catch (ResponseDeserializationException ex)
        {
            throw Fail(operation, ex.StatusCode, "Maxio returned a response that could not be processed.");
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, $"{operation}: Maxio did not respond within {ex.Timeout}.");
        }
        catch (SdkConnectionException)
        {
            throw new BillingException(502, $"{operation}: Maxio could not be reached.");
        }
        catch (AuthSchemeException)
        {
            throw new BillingException(502, $"{operation}: Maxio credentials are missing or rejected.");
        }
    }

    private static CancellationTokenSource StartBudget(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static string NormalizeToken(string? idempotencyToken)
    {
        return string.IsNullOrWhiteSpace(idempotencyToken)
            ? Guid.NewGuid().ToString("N")
            : idempotencyToken.Trim();
    }

    private static string BuildReference(string username, string token) => $"{username}#{token}";

    private static bool IsOwnedBy(Subscription subscription, string username) =>
        !string.IsNullOrEmpty(subscription.Reference) &&
        subscription.Reference.StartsWith(username + "#", StringComparison.Ordinal);

    private static PlanDto ToPlanDto(Product product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.ToString(),
        ProductFamilyName = product.ProductFamily?.Name
    };

    private static SubscriptionDto ToDto(Subscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State?.ToString(),
        Paid = subscription.BalanceInCents is null || subscription.BalanceInCents <= 0,
        BalanceInCents = subscription.BalanceInCents,
        CurrentBillingAmountInCents = subscription.CurrentBillingAmountInCents,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CanceledAt = subscription.CanceledAt,
        OnHoldAt = subscription.OnHoldAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        Reference = subscription.Reference
    };

    private static SubscriptionDto ToPaidDto(Subscription subscription)
    {
        if (subscription.BalanceInCents is null)
        {
            throw new BillingException(
                422,
                "Maxio did not return the subscription balance, so payment status cannot be determined.");
        }

        var dto = ToDto(subscription);
        dto.Paid = subscription.BalanceInCents <= 0;
        return dto;
    }

    private static CurrencyPriceDto ToCurrencyPriceDto(CurrencyPrice price) => new()
    {
        Id = price.Id,
        Currency = price.Currency,
        Price = price.Price,
        Role = price.Role?.ToString()
    };

    private static decimal QuantityOf(QuantityAllocationPreviewItem? quantity)
    {
        if (quantity is null)
        {
            return 0m;
        }

        if (quantity.TryGetInt(out var integer))
        {
            return integer;
        }

        if (quantity.TryGetString(out var text) &&
            decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0m;
    }

    private static string Describe(ErrorListResponseModel? error) =>
        error is null ? string.Empty : string.Join("; ", error.Errors);

    private static string Describe(ErrorArrayMapResponseModel? error)
    {
        if (error?.Errors is null)
        {
            return string.Empty;
        }

        return string.Join("; ", error.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));
    }

    private static string Describe(CustomerErrorResponseModel? error)
    {
        if (error?.Errors is null)
        {
            return string.Empty;
        }

        if (error.Errors.TryGetListOfString(out var messages))
        {
            return string.Join("; ", messages);
        }

        if (error.Errors.TryGetCustomerError(out var customerError))
        {
            return customerError.Customer ?? string.Empty;
        }

        return string.Empty;
    }

    private static string Describe(CancelSubscriptionErrorResponse? error)
    {
        if (error is null)
        {
            return string.Empty;
        }

        if (error.TryGetErrorListResponseModel(out var list))
        {
            return Describe(list);
        }

        if (error.TryGetSingleErrorResponseModel(out var single))
        {
            return single.Error;
        }

        return string.Empty;
    }

    private static string RawReason<TError>(ApiException<TError> exception) where TError : ApiError =>
        exception.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : exception.Message;

    private static BillingException Fail(string operation, HttpStatusCode statusCode, string reason)
    {
        var code = (int)statusCode;
        var mapped = code switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 400 and < 500 => code,
            _ => 502
        };

        var message = string.IsNullOrWhiteSpace(reason)
            ? $"{operation}: Maxio rejected the request."
            : $"{operation}: {reason}";

        return new BillingException(mapped, message);
    }

    private static string Slug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "plan";
        }

        var chars = value.Trim().ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();

        var slug = new string(chars).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        return string.IsNullOrEmpty(slug) ? "plan" : slug;
    }

    private static string ShortToken(string token) =>
        token.Length <= 8 ? token : token[..8];
}
