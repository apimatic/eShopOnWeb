using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Models;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Fronts Maxio Advanced Billing for the shopper and staff subscription features.
/// </summary>
public sealed class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly (int Id, string Name)[] SeededBrands =
    [
        (1, "Azure"),
        (2, ".NET"),
        (3, "Visual Studio"),
        (4, "SQL Server"),
        (5, "Other")
    ];

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync()
    {
        var (products, truncated) = await ListAllProductsAsync(includeArchived: false);
        return (products.Select(MapPlan).ToList(), truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle)
    {
        planHandle = planHandle?.Trim();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(400, "A plan handle is required.");
        }

        var plan = await RequirePlanAsync(planHandle);
        await EnsureNoCardRequiredAsync(plan);
        var email = await GetEmailAsync(username);
        var customer = await GetOrCreateCustomerAsync(username, email);
        if (customer.Id is not int customerId)
        {
            throw new MaxioBillingException(502, "Maxio did not return a customer id.");
        }

        var collectionMethod = await GetCollectionMethodAsync();
        var key = $"subscribe|{username}|{planHandle.ToLowerInvariant()}";
        var subscription = await _converge.Once<Subscription>(
            key,
            find: async _ =>
            {
                var (live, _) = await ListCustomerSubscriptionsAsync(customerId);
                foreach (var candidate in live)
                {
                    if (candidate.State is not null && IsTerminal(candidate.State))
                    {
                        continue;
                    }

                    var handle = candidate.Product?.Handle;
                    if (handle is null && candidate.Id is int candidateId)
                    {
                        try
                        {
                            handle = (await ReadSubscriptionAsync(candidateId)).Product?.Handle;
                        }
                        catch (MaxioBillingException)
                        {
                            // Keep the candidate out of the match when its detail cannot be read.
                        }
                    }

                    if (string.Equals(handle, planHandle, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }

                return null;
            },
            write: async _ =>
            {
                var body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle ?? planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collectionMethod
                    },
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<SubscriptionResponse, CreateSubscriptionError>(
                    ct => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest { Body = body },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
                return response.Subscription
                    ?? throw new MaxioBillingException(502, "Maxio did not return the created subscription.");
            },
            CancellationToken.None);

        return MapSubscription(subscription);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string username, int subscriptionId)
    {
        var subscription = await RequireOwnedSubscriptionAsync(username, subscriptionId);
        return MapSubscription(subscription);
    }

    public async Task<SubscriptionDto> PauseAsync(string username, int subscriptionId)
    {
        var subscription = await RequireOwnedSubscriptionAsync(username, subscriptionId);
        if (subscription.State == SubscriptionState.OnHold)
        {
            return MapSubscription(subscription);
        }

        var key = $"pause|{subscriptionId}";
        var result = await _converge.Once<Subscription>(
            key,
            find: async _ =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId);
                return current.State == SubscriptionState.OnHold ? current : null;
            },
            write: async _ =>
            {
                var body = new PauseRequest { AdditionalProperties = NewToken() };
                var response = await ExecuteAsync<SubscriptionResponse, PauseSubscriptionError>(
                    ct => _client.SubscriptionStatus.PauseSubscription(
                        new PauseSubscriptionRequest { SubscriptionId = subscriptionId, Body = body },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
                return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId);
            },
            CancellationToken.None);

        return MapSubscription(result);
    }

    public async Task<SubscriptionDto> ResumeAsync(string username, int subscriptionId)
    {
        var subscription = await RequireOwnedSubscriptionAsync(username, subscriptionId);
        if (subscription.State is not null &&
            (subscription.State == SubscriptionState.Active || subscription.State == SubscriptionState.Trialing))
        {
            return MapSubscription(subscription);
        }

        if (subscription.State != SubscriptionState.OnHold)
        {
            throw new MaxioBillingException(
                409,
                $"Subscription {subscriptionId} is {subscription.State?.Value ?? "in an unknown state"} and cannot be resumed.");
        }

        var key = $"resume|{subscriptionId}";
        var result = await _converge.Once<Subscription>(
            key,
            find: async _ =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId);
                return current.State is not null && current.State != SubscriptionState.OnHold ? current : null;
            },
            write: async _ =>
            {
                var response = await ExecuteAsync<SubscriptionResponse, ResumeSubscriptionError>(
                    ct => _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
                return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId);
            },
            CancellationToken.None);

        return MapSubscription(result);
    }

    public async Task<SubscriptionDto> CancelAsync(string username, int subscriptionId)
    {
        var subscription = await RequireOwnedSubscriptionAsync(username, subscriptionId);
        if (subscription.State == SubscriptionState.Canceled)
        {
            return MapSubscription(subscription);
        }

        if (subscription.State == SubscriptionState.Expired)
        {
            throw new MaxioBillingException(409, $"Subscription {subscriptionId} has already expired.");
        }

        var key = $"cancel|{subscriptionId}";
        var result = await _converge.Once<Subscription>(
            key,
            find: async _ =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId);
                return current.State == SubscriptionState.Canceled ? current : null;
            },
            write: async _ =>
            {
                var body = new CancellationRequest
                {
                    Subscription = new CancellationOptions { CancellationMessage = "Canceled by the shopper." },
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<SubscriptionResponse, CancelSubscriptionError>(
                    ct => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId, Body = body },
                        cancellationToken: ct),
                    error => error.TryGetCancelSubscriptionErrorResponse(out var payload) ? Messages(payload) : null);
                return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId);
            },
            CancellationToken.None);

        return MapSubscription(result);
    }

    public async Task<SubscriptionDto> RestartAsync(string username, int subscriptionId)
    {
        var subscription = await RequireOwnedSubscriptionAsync(username, subscriptionId);
        if (subscription.State is not null && !IsRestartable(subscription.State))
        {
            throw new MaxioBillingException(
                409,
                $"Subscription {subscriptionId} is {subscription.State.Value} and cannot be restarted.");
        }

        var key = $"restart|{subscriptionId}";
        var result = await _converge.Once<Subscription>(
            key,
            find: async _ =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId);
                return current.State is not null && !IsRestartable(current.State) ? current : null;
            },
            write: async _ =>
            {
                var body = new ReactivateSubscriptionRequest
                {
                    Resume = Resume.Bool(false),
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<SubscriptionResponse, ReactivateSubscriptionError>(
                    ct => _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId, Body = body },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
                return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId);
            },
            CancellationToken.None);

        return MapSubscription(result);
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(string username, int subscriptionId, string? planHandle)
    {
        planHandle = planHandle?.Trim();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(400, "A plan handle is required.");
        }

        await RequirePlanAsync(planHandle);
        var subscription = await RequireOwnedSubscriptionAsync(username, subscriptionId);
        if (string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
        {
            return MapSubscription(subscription);
        }

        var key = $"switch|{subscriptionId}|{planHandle.ToLowerInvariant()}";
        var result = await _converge.Once<Subscription>(
            key,
            find: async _ =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId);
                return string.Equals(current.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase)
                    ? current
                    : null;
            },
            write: async _ => await SwitchCoreAsync(subscriptionId, planHandle, subscription.State),
            CancellationToken.None);

        return MapSubscription(result);
    }

    public async Task<UsageDayDto> GetUsageAsync(string username, int subscriptionId, DateOnly date)
    {
        await RequireOwnedSubscriptionAsync(username, subscriptionId);
        var components = await ListSubscriptionComponentsAsync(subscriptionId);
        var response = new UsageDayDto
        {
            SubscriptionId = subscriptionId,
            Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };

        foreach (var component in components)
        {
            if (component.Kind != ComponentKind.MeteredComponent || component.ArchivedAt is not null)
            {
                continue;
            }

            var componentId = component.ComponentId ?? component.Id;
            if (componentId is not int id)
            {
                continue;
            }

            var (usages, truncated) = await ListUsagesAsync(subscriptionId, id, date);
            response.Components.Add(new UsageComponentDto
            {
                ComponentId = id,
                Name = component.Name,
                UnitName = component.UnitName,
                Quantity = usages.Sum(usage => QuantityValue(usage.Quantity)),
                Truncated = truncated
            });
            response.Truncated |= truncated;
        }

        response.TotalQuantity = response.Components.Sum(component => component.Quantity);
        return response;
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new MaxioBillingException(400, "A plan name is required.");
        }

        var priceInCents = ResolveCents(request.PriceInCents, request.MonthlyPrice, "monthly price");
        if (priceInCents < 0)
        {
            throw new MaxioBillingException(400, "The monthly price cannot be negative.");
        }

        var brand = await ResolveBrandAsync(request.BrandId, request.Brand);
        var family = await GetOrCreateFamilyAsync(brand.Brand);
        var familyId = family.Id
            ?? throw new MaxioBillingException(502, "Maxio did not return a product family id.");
        var handle = Slug(name);
        var key = $"plan|{handle}";

        var product = await _converge.Once<Product>(
            key,
            find: async _ =>
            {
                var (products, _) = await ListAllProductsAsync(includeArchived: true);
                return products.FirstOrDefault(product =>
                    string.Equals(product.Handle, handle, StringComparison.OrdinalIgnoreCase));
            },
            write: async _ =>
            {
                var body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = name,
                        PriceInCents = priceInCents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false
                    },
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<ProductResponse, CreateProductError>(
                    ct => _client.Products.CreateProduct(
                        new CreateProductRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Body = body
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
                return response.Product;
            },
            CancellationToken.None);

        return MapPlan(product);
    }

    public async Task<CurrencyPriceDto> CreateCurrencyPriceAsync(int planId, CreateCurrencyPriceRequest request)
    {
        var currency = request.Currency?.Trim();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new MaxioBillingException(400, "A currency is required.");
        }

        var priceInCents = ResolveCurrencyCents(request.PriceInCents ?? request.AmountInCents, request.Price);
        if (priceInCents < 0)
        {
            throw new MaxioBillingException(400, "The price cannot be negative.");
        }

        var product = await ReadProductAsync(planId);
        var pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
        if (pricePointId is not int pricePoint)
        {
            throw new MaxioBillingException(409, $"Plan {planId} has no default price point to price.");
        }

        var currentPricePoint = await ReadPricePointAsync(planId, pricePoint);
        if (currentPricePoint.Type == PricePointType.Custom)
        {
            throw new MaxioBillingException(409, "A custom price point cannot be given currency prices.");
        }

        await ValidateCurrencyAsync(currency);
        var key = $"currency|{pricePoint}|{currency.ToUpperInvariant()}|{priceInCents}";

        var price = await _converge.Once<CurrencyPrice>(
            key,
            find: async _ =>
            {
                var current = await ReadPricePointAsync(planId, pricePoint);
                return current.CurrencyPrices?.FirstOrDefault(price =>
                    string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase));
            },
            write: async _ =>
            {
                var body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                    {
                        new()
                        {
                            Currency = currency.ToUpperInvariant(),
                            Price = priceInCents,
                            Role = CurrencyPriceRole.Baseline
                        }
                    },
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    ct => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePoint,
                            Body = body
                        },
                        cancellationToken: ct),
                    error => error.TryGetErrorArrayMapResponse1(out var payload) ? Messages(payload) : null);
                return response.CurrencyPrices.FirstOrDefault(price =>
                           string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase))
                       ?? response.CurrencyPrices.First();
            },
            CancellationToken.None);

        return MapCurrencyPrice(price);
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int subscriptionId, DateTimeOffset date)
    {
        if (date <= DateTimeOffset.UtcNow)
        {
            throw new MaxioBillingException(400, "The next billing date must be in the future.");
        }

        var subscription = await ReadSubscriptionAsync(subscriptionId);
        if (subscription.State == SubscriptionState.Canceled || subscription.State == SubscriptionState.Expired)
        {
            throw new MaxioBillingException(
                409,
                $"Subscription {subscriptionId} is {subscription.State.Value} and its billing date cannot be changed.");
        }

        var key = $"nextbilling|{subscriptionId}|{date.UtcDateTime:yyyy-MM-dd}";
        var result = await _converge.Once<Subscription>(
            key,
            find: async _ =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId);
                return SameDay(current.CurrentPeriodEndsAt, date) ? current : null;
            },
            write: async _ =>
            {
                var body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription { NextBillingAt = date },
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<SubscriptionResponse, UpdateSubscriptionError>(
                    ct => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest { SubscriptionId = subscriptionId, Body = body },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
                return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId);
            },
            CancellationToken.None);

        return MapSubscription(result);
    }

    private async Task<Subscription> SwitchCoreAsync(int subscriptionId, string planHandle, SubscriptionState? state)
    {
        if (state == SubscriptionState.OnHold)
        {
            await ExecuteAsync<SubscriptionResponse, ResumeSubscriptionError>(
                ct => _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: ct),
                error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
            return await MigrateAsync(subscriptionId, planHandle);
        }

        if (state is not null && IsRestartable(state))
        {
            return await UpdateAndReactivateAsync(subscriptionId, planHandle);
        }

        try
        {
            return await MigrateAsync(subscriptionId, planHandle);
        }
        catch (MaxioBillingException ex) when (ex.StatusCode is 400 or 409 or 422)
        {
            return await UpdateAndReactivateAsync(subscriptionId, planHandle);
        }
    }

    private async Task<Subscription> MigrateAsync(int subscriptionId, string planHandle)
    {
        var body = new SubscriptionProductMigrationRequest
        {
            Migration = new SubscriptionProductMigration
            {
                ProductHandle = planHandle,
                PreservePeriod = true
            },
            AdditionalProperties = NewToken()
        };
        var response = await ExecuteAsync<SubscriptionResponse, MigrateSubscriptionProductError>(
            ct => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest { SubscriptionId = subscriptionId, Body = body },
                cancellationToken: ct),
            error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
        return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId);
    }

    private async Task<Subscription> UpdateAndReactivateAsync(int subscriptionId, string planHandle)
    {
        var updateBody = new UpdateSubscriptionRequest
        {
            Subscription = new UpdateSubscription { ProductHandle = planHandle },
            AdditionalProperties = NewToken()
        };
        await ExecuteAsync<SubscriptionResponse, UpdateSubscriptionError>(
            ct => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest { SubscriptionId = subscriptionId, Body = updateBody },
                cancellationToken: ct),
            error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);

        var reactivateBody = new ReactivateSubscriptionRequest
        {
            Resume = Resume.Bool(false),
            AdditionalProperties = NewToken()
        };
        var response = await ExecuteAsync<SubscriptionResponse, ReactivateSubscriptionError>(
            ct => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId, Body = reactivateBody },
                cancellationToken: ct),
            error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
        return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId);
    }

    private async Task<(IReadOnlyList<Product> Products, bool Truncated)> ListAllProductsAsync(bool includeArchived)
    {
        var products = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListProductsRequest
            {
                Page = page,
                PerPage = PageSize,
                IncludeArchived = includeArchived
            };
            var response = await ExecuteAsync<IReadOnlyList<ProductResponse>, RawError>(
                ct => _client.Products.ListProducts(request, cancellationToken: ct),
                ReadRaw);
            foreach (var item in response)
            {
                if (item.Product is { } product)
                {
                    products.Add(product);
                }
            }

            if (response.Count < PageSize)
            {
                return (products, false);
            }
        }

        return (products, true);
    }

    private async Task<Product> RequirePlanAsync(string planHandle)
    {
        var (products, _) = await ListAllProductsAsync(includeArchived: false);
        var match = products.FirstOrDefault(product =>
            string.Equals(product.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        return match ?? throw new MaxioBillingException(404, $"Plan '{planHandle}' was not found.");
    }

    private async Task<Product> ReadProductAsync(int productId)
    {
        var response = await ExecuteAsync<ProductResponse, RawError>(
            ct => _client.Products.ReadProduct(
                new ReadProductRequest { ProductId = productId },
                cancellationToken: ct),
            ReadRaw);
        return response.Product;
    }

    private async Task EnsureNoCardRequiredAsync(Product plan)
    {
        if (plan.RequireCreditCard != true || plan.Id is not int productId)
        {
            return;
        }

        try
        {
            var body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = plan.Name ?? plan.Handle ?? "Plan",
                    Description = plan.Description ?? plan.Name ?? plan.Handle ?? "Plan",
                    PriceInCents = plan.PriceInCents ?? 0,
                    Interval = plan.Interval ?? 1,
                    IntervalUnit = plan.IntervalUnit ?? IntervalUnit.Month,
                    Handle = plan.Handle,
                    RequireCreditCard = false
                },
                AdditionalProperties = NewToken()
            };
            await ExecuteAsync<ProductResponse, UpdateProductError>(
                ct => _client.Products.UpdateProduct(
                    new UpdateProductRequest { ProductId = productId, Body = body },
                    cancellationToken: ct),
                error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
        }
        catch (MaxioBillingException exception)
        {
            _logger.LogWarning(
                exception,
                "Could not disable the credit-card requirement on plan {Handle}; continuing with its original settings.",
                plan.Handle);
        }
    }

    private async Task<ProductPricePoint> ReadPricePointAsync(int productId, int pricePointId)
    {
        var response = await ExecuteAsync<ProductPricePointResponse, RawError>(
            ct => _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(productId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                },
                cancellationToken: ct),
            ReadRaw);
        return response.PricePoint;
    }

    private async Task ValidateCurrencyAsync(string currency)
    {
        var site = await ReadSiteAsync();
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new MaxioBillingException(
                400,
                $"'{currency}' is the site's primary currency; choose another currency.");
        }

        var configured = site.NonPrimaryCurrencies;
        if (configured is { Count: > 0 } &&
            !configured.Any(value => string.Equals(value, currency, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MaxioBillingException(400, $"Currency '{currency}' is not enabled on this site.");
        }
    }

    private async Task<Site> ReadSiteAsync()
    {
        var response = await ExecuteAsync<SiteResponse, RawError>(
            ct => _client.Sites.ReadSite(cancellationToken: ct),
            ReadRaw);
        return response.Site;
    }

    private async Task<CollectionMethod> GetCollectionMethodAsync()
    {
        var site = await ReadSiteAsync();
        var preferred = site.DefaultPaymentCollectionMethod;
        if (CollectionMethod.TryGetKnownValue(preferred, out var known) &&
            (known == CollectionMethod.Remittance || known == CollectionMethod.Invoice))
        {
            return known!;
        }

        return site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;
    }

    private async Task<Customer?> FindCustomerAsync(string reference)
    {
        try
        {
            var response = await ExecuteAsync<CustomerResponse, RawError>(
                ct => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: ct),
                ReadRaw);
            return response.Customer;
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Customer> GetOrCreateCustomerAsync(string reference, string email)
    {
        if (await FindCustomerAsync(reference) is { } existing)
        {
            return existing;
        }

        var key = $"customer|{reference}";
        return await _converge.Once<Customer>(
            key,
            find: _ => FindCustomerAsync(reference),
            write: async _ =>
            {
                var (firstName, lastName) = SplitName(reference, email);
                var body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = email,
                        Reference = reference
                    },
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<CustomerResponse, CreateCustomerError>(
                    ct => _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest { Body = body },
                        cancellationToken: ct),
                    error => error.TryGetCustomerErrorResponse1(out var payload) ? Messages(payload) : null);
                return response.Customer;
            },
            CancellationToken.None);
    }

    private async Task<(IReadOnlyList<Subscription> Subscriptions, bool Truncated)> ListCustomerSubscriptionsAsync(
        int customerId)
    {
        var subscriptions = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListSubscriptionsRequest
            {
                Page = page,
                PerPage = PageSize,
                CustomerId = customerId
            };
            var response = await ExecuteAsync<IReadOnlyList<SubscriptionResponse>, RawError>(
                ct => _client.Subscriptions.ListSubscriptions(request, cancellationToken: ct),
                ReadRaw);
            foreach (var item in response)
            {
                if (item.Subscription is { } subscription)
                {
                    subscriptions.Add(subscription);
                }
            }

            if (response.Count < PageSize)
            {
                return (subscriptions, false);
            }
        }

        return (subscriptions, true);
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId)
    {
        var response = await ExecuteAsync<SubscriptionResponse, RawError>(
            ct => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct),
            ReadRaw);
        return response.Subscription
            ?? throw new MaxioBillingException(404, $"Subscription {subscriptionId} was not found.");
    }

    private async Task<Subscription> RequireOwnedSubscriptionAsync(string username, int subscriptionId)
    {
        var customer = await FindCustomerAsync(username);
        if (customer?.Id is not int customerId)
        {
            throw new MaxioBillingException(404, "No Maxio customer exists for this shopper.");
        }

        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId);
        if (subscriptions.All(subscription => subscription.Id != subscriptionId))
        {
            if (truncated)
            {
                throw new MaxioBillingException(
                    503,
                    "Could not verify subscription ownership because the subscription list was truncated.");
            }

            throw new MaxioBillingException(
                404,
                $"Subscription {subscriptionId} was not found for this shopper.");
        }

        return await ReadSubscriptionAsync(subscriptionId);
    }

    private async Task<IReadOnlyList<SubscriptionComponent>> ListSubscriptionComponentsAsync(int subscriptionId)
    {
        var response = await ExecuteAsync<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
            ct => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct),
            ReadRaw);
        return response
            .Where(item => item.Component is not null)
            .Select(item => item.Component!)
            .ToList();
    }

    private async Task<(IReadOnlyList<Usage> Usages, bool Truncated)> ListUsagesAsync(
        int subscriptionId,
        int componentId,
        DateOnly date)
    {
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);
        var usages = new List<Usage>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListUsagesRequest
            {
                SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                ComponentId = ComponentIdModel.Int(componentId),
                SinceDate = start,
                UntilDate = end,
                Page = page,
                PerPage = PageSize
            };
            var response = await ExecuteAsync<IReadOnlyList<UsageResponse>, RawError>(
                ct => _client.SubscriptionComponents.ListUsages(request, cancellationToken: ct),
                ReadRaw);
            foreach (var item in response)
            {
                if (item.Usage is { } usage &&
                    usage.CreatedAt is { } createdAt &&
                    createdAt.Date == date.ToDateTime(TimeOnly.MinValue))
                {
                    usages.Add(usage);
                }
            }

            if (response.Count < PageSize)
            {
                return (usages, false);
            }
        }

        return (usages, true);
    }

    private async Task<ProductFamily?> FindFamilyAsync(string name)
    {
        var response = await ExecuteAsync<IReadOnlyList<ProductFamilyResponse>, RawError>(
            ct => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: ct),
            ReadRaw);
        return response
            .Select(item => item.ProductFamily)
            .FirstOrDefault(family => family is not null &&
                string.Equals(family.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<ProductFamily> GetOrCreateFamilyAsync(string name)
    {
        var key = $"family|{name.Trim().ToLowerInvariant()}";
        return await _converge.Once<ProductFamily>(
            key,
            find: _ => FindFamilyAsync(name),
            write: async _ =>
            {
                var body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily
                    {
                        Name = name.Trim(),
                        Handle = Slug(name)
                    },
                    AdditionalProperties = NewToken()
                };
                var response = await ExecuteAsync<ProductFamilyResponse, CreateProductFamilyError>(
                    ct => _client.ProductFamilies.CreateProductFamily(
                        new CreateProductFamilyOperationRequest { Body = body },
                        cancellationToken: ct),
                    error => error.TryGetErrorListResponse1(out var payload) ? Messages(payload) : null);
                return response.ProductFamily
                    ?? throw new MaxioBillingException(502, "Maxio did not return the created product family.");
            },
            CancellationToken.None);
    }

    private async Task<CatalogBrand> ResolveBrandAsync(int? brandId, string? brandName)
    {
        try
        {
            if (brandId is int id)
            {
                var brand = await _brands.GetByIdAsync(id);
                if (brand is not null)
                {
                    return brand;
                }
            }
            else if (!string.IsNullOrWhiteSpace(brandName))
            {
                var brands = await _brands.ListAsync();
                var brand = brands.FirstOrDefault(candidate =>
                    string.Equals(candidate.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (brand is not null)
                {
                    return brand;
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not read the catalog brand store; using the seeded brand mapping.");
        }

        if (brandId is int fallbackId)
        {
            var seeded = SeededBrands.FirstOrDefault(candidate => candidate.Id == fallbackId);
            if (!string.IsNullOrEmpty(seeded.Name))
            {
                return new CatalogBrand(seeded.Name);
            }

            throw new MaxioBillingException(400, $"Brand {fallbackId} was not found in the shop catalog.");
        }

        if (!string.IsNullOrWhiteSpace(brandName))
        {
            var seeded = SeededBrands.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, brandName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(seeded.Name))
            {
                return new CatalogBrand(seeded.Name);
            }

            throw new MaxioBillingException(400, $"Brand '{brandName}' was not found in the shop catalog.");
        }

        throw new MaxioBillingException(400, "A brandId (or brand name) is required.");
    }

    private async Task<string> GetEmailAsync(string username)
    {
        try
        {
            var user = await _users.FindByNameAsync(username);
            if (!string.IsNullOrWhiteSpace(user?.Email))
            {
                return user!.Email!;
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not read the shopper's email from the identity store; using the username.");
        }

        return username;
    }

    private async Task<T> ExecuteAsync<T, TError>(
        Func<CancellationToken, Task<T>> call,
        Func<TError, string?> readError)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (ApiException<TError> ex)
        {
            throw Translate(ex, readError(ex.Error));
        }
        catch (ResponseDeserializationException ex)
        {
            throw Translate(ex, "Maxio returned a response that could not be processed.");
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioBillingException(504, "Maxio did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioBillingException(502, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioBillingException(502, "Maxio credentials are not configured.", ex);
        }
    }

    private MaxioBillingException Translate(ApiException exception, string? message)
    {
        var status = (int)exception.StatusCode;
        var mapped = status switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 500 => 502,
            >= 400 and < 500 => status,
            _ => 400
        };
        var text = string.IsNullOrWhiteSpace(message) ? exception.Message : message!;
        _logger.LogWarning(
            "Maxio call {Method} {Uri} failed with {Status}: {Message}",
            exception.Method,
            exception.RequestUri,
            status,
            text);
        return new MaxioBillingException(mapped, text, exception);
    }

    private static AdditionalProperties NewToken()
    {
        var properties = new AdditionalProperties();
        properties.Set("uniqueness_token", Guid.NewGuid().ToString("D"));
        return properties;
    }

    private static string? ReadRaw(RawError error)
    {
        var body = error.ReadAsString();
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
                        return string.Join("; ", errors.EnumerateArray().Select(value =>
                            value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString()));
                    }

                    return errors.ToString();
                }

                if (root.TryGetProperty("error", out var single) && single.ValueKind == JsonValueKind.String)
                {
                    return single.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: fall back to the raw body.
        }

        return string.IsNullOrWhiteSpace(body) ? null : body;
    }

    private static string? Messages(ErrorListResponse1 error) =>
        error.Errors.Count == 0 ? null : string.Join("; ", error.Errors);

    private static string? Messages(CustomerErrorResponse1 error) =>
        error.Errors is null
            ? null
            : error.Errors.Match(
                onCustomerError: customerError => customerError.Customer,
                onListOfString: messages => messages.Count == 0 ? null : string.Join("; ", messages),
                otherwise: _ => null);

    private static string? Messages(ErrorArrayMapResponse1 error) =>
        error.Errors is null || error.Errors.Count == 0
            ? null
            : string.Join("; ", error.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));

    private static string? Messages(CancelSubscriptionErrorResponse error) =>
        error.Match(
            onErrorListResponse1: Messages,
            onSingleErrorResponse1: single => single.Error,
            otherwise: _ => null);

    private static long ResolveCents(long? explicitCents, decimal? amount, string label)
    {
        if (explicitCents is long value)
        {
            return value;
        }

        if (amount is decimal major)
        {
            return (long)Math.Round(major * 100m, MidpointRounding.AwayFromZero);
        }

        throw new MaxioBillingException(400, $"A {label} is required.");
    }

    private static int ResolveCurrencyCents(int? explicitCents, decimal? amount)
    {
        if (explicitCents is int value)
        {
            return value;
        }

        if (amount is decimal major)
        {
            return (int)Math.Round(major * 100m, MidpointRounding.AwayFromZero);
        }

        throw new MaxioBillingException(400, "A price is required.");
    }

    private static decimal QuantityValue(Quantity1? quantity)
    {
        if (quantity is null)
        {
            return 0;
        }

        if (quantity.TryGetInt(out var integer))
        {
            return integer;
        }

        if (quantity.TryGetString(out var text) &&
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return 0;
    }

    private static (string FirstName, string LastName) SplitName(string reference, string email)
    {
        var source = string.IsNullOrWhiteSpace(email) ? reference : email;
        var atIndex = source.IndexOf('@');
        var local = atIndex > 0 ? source[..atIndex] : source;
        local = local.Trim();
        if (string.IsNullOrWhiteSpace(local))
        {
            local = "Shopper";
        }

        return (local.Length <= 50 ? local : local[..50], "Shopper");
    }

    private static bool IsTerminal(SubscriptionState state) =>
        state == SubscriptionState.Canceled ||
        state == SubscriptionState.Expired ||
        state == SubscriptionState.FailedToCreate;

    private static bool IsRestartable(SubscriptionState state) =>
        state == SubscriptionState.Canceled ||
        state == SubscriptionState.Unpaid ||
        state == SubscriptionState.TrialEnded;

    private static bool SameDay(DateTimeOffset? left, DateTimeOffset right) =>
        left is { } value && value.UtcDateTime.Date == right.UtcDateTime.Date;

    private static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        var lastWasDash = false;
        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                lastWasDash = false;
            }
            else if (!lastWasDash && builder.Length > 0)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? "plan" : slug;
    }

    private static PlanDto MapPlan(Product product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        PriceInCents = product.PriceInCents,
        MonthlyPrice = product.PriceInCents is long cents ? cents / 100m : null,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        Brand = product.ProductFamily?.Name,
        ProductFamilyId = product.ProductFamily?.Id,
        RequireCreditCard = product.RequireCreditCard,
        ArchivedAt = product.ArchivedAt
    };

    private static SubscriptionDto MapSubscription(Subscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State?.Value,
        Paid = (subscription.BalanceInCents ?? 0) <= 0,
        BalanceInCents = subscription.BalanceInCents,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CanceledAt = subscription.CanceledAt,
        ProductId = subscription.Product?.Id,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        CustomerId = subscription.Customer?.Id,
        Currency = subscription.Currency,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod?.Value
    };

    private static CurrencyPriceDto MapCurrencyPrice(CurrencyPrice price) => new()
    {
        Id = price.Id,
        Currency = price.Currency,
        Price = price.Price,
        PriceInCents = price.Price is double value ? (int)Math.Round(value) : null,
        Role = price.Role?.Value,
        ProductPricePointId = price.ProductPricePointId
    };
}
