using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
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
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Fronts the Maxio Advanced Billing SDK and maps its records to the shop's subscription surface.
/// </summary>
public sealed class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IRepository<CatalogBrand> brands,
        IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _httpContextAccessor = httpContextAccessor;
    }

    public string CurrentUsername
    {
        get
        {
            var username = _httpContextAccessor.HttpContext?.User?.Identity?.Name;
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new MaxioBillingException(401, "A signed-in shopper is required.");
            }

            return username;
        }
    }

    public CancellationToken RequestAborted =>
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

    public Task<PlanListDto> ListPlansAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            var (products, truncated) = await ListAllProductsAsync(cancellationToken);
            var plans = products
                .Where(product => product.ArchivedAt is null)
                .Select(ToPlanDto)
                .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new PlanListDto(plans, truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(string planHandle, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                throw new MaxioBillingException(400, "A plan handle is required.");
            }

            var username = CurrentUsername;
            var (products, _) = await ListAllProductsAsync(cancellationToken);
            if (!products.Any(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal)))
            {
                throw new MaxioBillingException(400, $"Unknown plan handle '{planHandle}'.");
            }

            var customer = await GetCustomerAsync(username, cancellationToken);
            var customerId = customer.Id
                ?? throw new MaxioBillingException(502, "Maxio did not return a customer id.");
            var collectionMethod = await ResolveCollectionMethodAsync(cancellationToken);

            var subscription = await _converge.Once(
                $"subscribe:{customerId}:{planHandle}",
                token => FindCustomerSubscriptionAsync(customerId, planHandle, token),
                async token =>
                {
                    var response = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = collectionMethod,
                                    Reference = BuildSubscriptionReference(username, planHandle)
                                }
                            }
                        },
                        cancellationToken: token);
                    return response.Subscription
                        ?? throw new MaxioBillingException(502, "Maxio did not return the created subscription.");
                },
                cancellationToken);

            return ToDto(subscription, requireBalance: false);
        });

    public Task<SubscriptionDto> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            var subscription = await GetOwnedSubscriptionAsync(CurrentUsername, subscriptionId, cancellationToken);
            return ToDto(subscription, requireBalance: true);
        });

    public Task<SubscriptionDto> PauseAsync(int subscriptionId, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            await GetOwnedSubscriptionAsync(CurrentUsername, subscriptionId, cancellationToken);
            var subscription = await _converge.Once(
                $"pause:{subscriptionId}",
                token => FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.OnHold.Value, token),
                async token =>
                {
                    var response = await _client.SubscriptionStatus.PauseSubscription(
                        new PauseSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new PauseRequest()
                        },
                        cancellationToken: token);
                    return response.Subscription
                        ?? throw new MaxioBillingException(502, "Maxio did not return the subscription.");
                },
                cancellationToken);
            return ToDto(subscription, requireBalance: false);
        });

    public Task<SubscriptionDto> ResumeAsync(int subscriptionId, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            await GetOwnedSubscriptionAsync(CurrentUsername, subscriptionId, cancellationToken);
            var subscription = await _converge.Once(
                $"resume:{subscriptionId}",
                async token => await FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.Active.Value, token)
                    ?? await FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.Trialing.Value, token),
                async token =>
                {
                    var response = await _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: token);
                    return response.Subscription
                        ?? throw new MaxioBillingException(502, "Maxio did not return the subscription.");
                },
                cancellationToken);
            return ToDto(subscription, requireBalance: false);
        });

    public Task<SubscriptionDto> CancelAsync(int subscriptionId, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            await GetOwnedSubscriptionAsync(CurrentUsername, subscriptionId, cancellationToken);
            var subscription = await _converge.Once(
                $"cancel:{subscriptionId}",
                token => FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.Canceled.Value, token),
                async token =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest { Subscription = new CancellationOptions() }
                        },
                        cancellationToken: token);
                    return response.Subscription
                        ?? throw new MaxioBillingException(502, "Maxio did not return the subscription.");
                },
                cancellationToken);
            return ToDto(subscription, requireBalance: false);
        });

    public Task<SubscriptionDto> RestartAsync(int subscriptionId, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            await GetOwnedSubscriptionAsync(CurrentUsername, subscriptionId, cancellationToken);
            var subscription = await _converge.Once(
                $"restart:{subscriptionId}",
                async token => await FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.Active.Value, token)
                    ?? await FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.Trialing.Value, token),
                async token =>
                {
                    var response = await _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                        cancellationToken: token);
                    return response.Subscription
                        ?? throw new MaxioBillingException(502, "Maxio did not return the subscription.");
                },
                cancellationToken);
            return ToDto(subscription, requireBalance: false);
        });

    public Task<SubscriptionDto> SwitchPlanAsync(int subscriptionId, string planHandle, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                throw new MaxioBillingException(400, "A plan handle is required.");
            }

            var owned = await GetOwnedSubscriptionAsync(CurrentUsername, subscriptionId, cancellationToken);
            var (products, _) = await ListAllProductsAsync(cancellationToken);
            if (!products.Any(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal)))
            {
                throw new MaxioBillingException(400, $"Unknown plan handle '{planHandle}'.");
            }

            if (string.Equals(owned.Product?.Handle, planHandle, StringComparison.Ordinal))
            {
                throw new MaxioBillingException(400, "The subscription is already on that plan.");
            }

            if (owned.State?.Value == SubscriptionState.Canceled.Value)
            {
                await _converge.Once(
                    $"restart:{subscriptionId}",
                    async token => await FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.Active.Value, token)
                        ?? await FindSubscriptionInStateAsync(subscriptionId, SubscriptionState.Trialing.Value, token),
                    async token =>
                    {
                        var response = await _client.SubscriptionStatus.ReactivateSubscription(
                            new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                            cancellationToken: token);
                        return response.Subscription
                            ?? throw new MaxioBillingException(502, "Maxio did not return the subscription.");
                    },
                    cancellationToken);
            }

            var subscription = await _converge.Once(
                $"switch:{subscriptionId}:{planHandle}",
                token => FindSubscriptionOnPlanAsync(subscriptionId, planHandle, token),
                async token =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                            }
                        },
                        cancellationToken: token);
                    return response.Subscription
                        ?? throw new MaxioBillingException(502, "Maxio did not return the subscription.");
                },
                cancellationToken);
            return ToDto(subscription, requireBalance: false);
        });

    public Task<UsageDayDto> GetUsageAsync(int subscriptionId, string dateText, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day))
            {
                throw new MaxioBillingException(400, "The date must be in YYYY-MM-DD format.");
            }

            var subscription = await GetOwnedSubscriptionAsync(CurrentUsername, subscriptionId, cancellationToken);
            var offset = subscription.CurrentPeriodEndsAt?.Offset
                ?? subscription.NextAssessmentAt?.Offset
                ?? TimeSpan.Zero;

            var componentsResponse = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest
                {
                    SubscriptionId = subscriptionId
                },
                cancellationToken: cancellationToken);

            var components = componentsResponse
                .Select(response => response.Component)
                .Where(component => component is not null
                    && component.ArchivedAt is null
                    && component.Kind?.Value == ComponentKind.MeteredComponent.Value)
                .Select(component => component!)
                .ToList();

            var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, offset);
            var until = since.AddDays(1);
            var results = new List<UsageComponentDto>();
            var truncated = false;
            decimal total = 0;

            foreach (var component in components)
            {
                if (component.ComponentId is not int componentId)
                {
                    continue;
                }

                var (usages, cut) = await ListUsagesAsync(subscriptionId, componentId, since, until, cancellationToken);
                truncated |= cut;
                var quantity = usages.Sum(usage => ToDecimal(usage.Usage.Quantity));
                total += quantity;
                results.Add(new UsageComponentDto(
                    componentId,
                    component.ComponentHandle,
                    component.Name,
                    component.UnitName,
                    quantity));
            }

            return new UsageDayDto(
                subscriptionId,
                day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                truncated,
                results,
                total);
        });

    public Task<PlanDto> CreatePlanAsync(CreatePlanInput input, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(input.Name))
            {
                throw new MaxioBillingException(400, "A plan name is required.");
            }

            if (input.MonthlyPriceInCents <= 0)
            {
                throw new MaxioBillingException(400, "A positive monthly price is required.");
            }

            CatalogBrand? brand = null;
            if (input.BrandId > 0)
            {
                brand = await _brands.GetByIdAsync(input.BrandId, cancellationToken);
            }
            else if (!string.IsNullOrWhiteSpace(input.BrandName))
            {
                var brands = await _brands.ListAsync(cancellationToken);
                brand = brands.FirstOrDefault(item =>
                    string.Equals(item.Brand, input.BrandName, StringComparison.OrdinalIgnoreCase));
            }

            if (brand is null)
            {
                throw new MaxioBillingException(400, input.BrandId > 0
                    ? $"Unknown brand id {input.BrandId}."
                    : $"Unknown brand '{input.BrandName}'.");
            }

            var family = await EnsureFamilyAsync(brand, cancellationToken);
            var familyId = family.Id
                ?? throw new MaxioBillingException(502, "Maxio did not return the product family id.");
            var handle = BuildPlanHandle(brand.Id, input.Name, input.MonthlyPriceInCents);

            var product = await _converge.Once(
                $"plan:{brand.Id}:{input.Name}:{input.MonthlyPriceInCents}",
                token => FindProductByHandleAsync(handle, token),
                async token =>
                {
                    var response = await _client.Products.CreateProduct(
                        new CreateProductRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = input.Name,
                                    Description = input.Name,
                                    PriceInCents = input.MonthlyPriceInCents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                    Handle = handle,
                                    RequireCreditCard = false
                                }
                            }
                        },
                        cancellationToken: token);
                    return response.Product;
                },
                cancellationToken);

            return ToPlanDto(product);
        });

    public Task<IReadOnlyList<CurrencyPriceDto>> AddCurrencyPriceAsync(
        int planId, string currency, int priceInCents, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(currency))
            {
                throw new MaxioBillingException(400, "A currency is required.");
            }

            if (priceInCents < 0)
            {
                throw new MaxioBillingException(400, "A non-negative price is required.");
            }

            var normalizedCurrency = currency.Trim().ToUpperInvariant();
            var product = await ReadProductAsync(planId, cancellationToken);
            if (product.ArchivedAt is not null)
            {
                throw new MaxioBillingException(400, $"Plan {planId} is archived.");
            }

            var pricePointId = product.DefaultProductPricePointId
                ?? throw new MaxioBillingException(400, $"Plan {planId} has no default price point.");

            var site = await ReadSiteAsync(cancellationToken);
            var configuredCurrencies = new List<string>();
            if (!string.IsNullOrWhiteSpace(site.Currency))
            {
                configuredCurrencies.Add(site.Currency.ToUpperInvariant());
            }

            if (site.NonPrimaryCurrencies is not null)
            {
                configuredCurrencies.AddRange(site.NonPrimaryCurrencies.Select(item => item.ToUpperInvariant()));
            }

            if (!configuredCurrencies.Contains(normalizedCurrency))
            {
                throw new MaxioBillingException(400,
                    $"Currency '{normalizedCurrency}' is not configured on the Maxio site.");
            }

            var pricePoint = await ReadPricePointAsync(planId, pricePointId, cancellationToken);
            var existing = pricePoint.CurrencyPrices?
                .FirstOrDefault(price => string.Equals(price.Currency, normalizedCurrency, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return new[] { ToCurrencyDto(existing) };
            }

            var roles = new List<CreateProductCurrencyPrice>
            {
                new() { Currency = normalizedCurrency, Price = priceInCents, Role = CurrencyPriceRole.Baseline }
            };

            if (pricePoint.TrialPriceInCents is not null)
            {
                roles.Add(new CreateProductCurrencyPrice
                {
                    Currency = normalizedCurrency,
                    Price = priceInCents,
                    Role = CurrencyPriceRole.Trial
                });
            }

            if (pricePoint.InitialChargeInCents is not null)
            {
                roles.Add(new CreateProductCurrencyPrice
                {
                    Currency = normalizedCurrency,
                    Price = priceInCents,
                    Role = CurrencyPriceRole.Initial
                });
            }

            var response = await _converge.Once(
                $"currency:{pricePointId}:{normalizedCurrency}",
                token => FindCurrencyPricesAsync(planId, pricePointId, normalizedCurrency, token),
                token => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest { CurrencyPrices = roles }
                    },
                    cancellationToken: token),
                cancellationToken);

            return (IReadOnlyList<CurrencyPriceDto>)response.CurrencyPrices.Select(ToCurrencyDto).ToList();
        });

    public Task<SubscriptionDto> SetNextBillingDateAsync(
        int subscriptionId, string dateText, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day))
            {
                throw new MaxioBillingException(400, "The date must be in YYYY-MM-DD format.");
            }

            var current = await ReadSubscriptionAsync(subscriptionId, cancellationToken);
            var offset = current.CurrentPeriodEndsAt?.Offset
                ?? current.NextAssessmentAt?.Offset
                ?? TimeSpan.Zero;
            var target = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, offset);
            var subscription = await _converge.Once(
                $"nextbilling:{subscriptionId}:{day:yyyy-MM-dd}",
                async token =>
                {
                    var found = await TryReadSubscriptionAsync(subscriptionId, token);
                    if (found?.CurrentPeriodEndsAt is { } ends
                        && ends.Date == day.ToDateTime(TimeOnly.MinValue).Date)
                    {
                        return found;
                    }

                    return null;
                },
                async token =>
                {
                    var response = await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { NextBillingAt = target }
                            }
                        },
                        cancellationToken: token);
                    return response.Subscription
                        ?? throw new MaxioBillingException(502, "Maxio did not return the subscription.");
                },
                cancellationToken);
            return ToDto(subscription, requireBalance: false);
        });

    private async Task<(List<Product> Items, bool Truncated)> ListAllProductsAsync(CancellationToken cancellationToken)
    {
        var items = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: cancellationToken);
            foreach (var item in response)
            {
                if (item.Product is { } product)
                {
                    items.Add(product);
                }
            }

            if (response.Count < PageSize)
            {
                return (items, false);
            }
        }

        return (items, true);
    }

    private async Task<(List<UsageResponse> Items, bool Truncated)> ListUsagesAsync(
        int subscriptionId, int componentId, DateTimeOffset since, DateTimeOffset until,
        CancellationToken cancellationToken)
    {
        var items = new List<UsageResponse>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.SubscriptionComponents.ListUsages(
                new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize
                },
                cancellationToken: cancellationToken);
            items.AddRange(response);
            if (response.Count < PageSize)
            {
                return (items, false);
            }
        }

        return (items, true);
    }

    private async Task<Customer> GetCustomerAsync(string username, CancellationToken cancellationToken)
    {
        var reference = username;
        return await _converge.Once(
            $"customer:{reference}",
            token => FindCustomerAsync(reference, token),
            async token =>
            {
                var (firstName, lastName, email) = SplitIdentity(username);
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
                                Reference = reference
                            }
                        }
                    },
                    cancellationToken: token);
                return response.Customer;
            },
            cancellationToken);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when ((int)exception.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription> GetOwnedSubscriptionAsync(
        string username, int subscriptionId, CancellationToken cancellationToken)
    {
        var customer = await GetCustomerAsync(username, cancellationToken);
        var subscription = await ReadSubscriptionAsync(subscriptionId, cancellationToken);
        if (subscription.Customer?.Id != customer.Id)
        {
            throw new MaxioBillingException(404, $"Subscription {subscriptionId} was not found.");
        }

        return subscription;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: cancellationToken);
        return response.Subscription
            ?? throw new MaxioBillingException(404, $"Subscription {subscriptionId} was not found.");
    }

    private async Task<Subscription?> TryReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadSubscriptionAsync(subscriptionId, cancellationToken);
        }
        catch (ApiException<RawError> exception) when ((int)exception.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindCustomerSubscriptionAsync(
        int customerId, string planHandle, CancellationToken cancellationToken)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);
        return response
            .Select(item => item.Subscription)
            .Where(subscription => subscription is not null)
            .FirstOrDefault(subscription => string.Equals(subscription!.Product?.Handle, planHandle,
                StringComparison.Ordinal) && subscription.State?.Value != SubscriptionState.Canceled.Value);
    }

    private async Task<Subscription?> FindSubscriptionInStateAsync(
        int subscriptionId, string state, CancellationToken cancellationToken)
    {
        var subscription = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
        return subscription?.State?.Value == state ? subscription : null;
    }

    private async Task<Subscription?> FindSubscriptionOnPlanAsync(
        int subscriptionId, string planHandle, CancellationToken cancellationToken)
    {
        var subscription = await TryReadSubscriptionAsync(subscriptionId, cancellationToken);
        return string.Equals(subscription?.Product?.Handle, planHandle, StringComparison.Ordinal)
            ? subscription
            : null;
    }

    private async Task<CollectionMethod> ResolveCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        if (site.RelationshipInvoicingEnabled == true)
        {
            if (!string.IsNullOrWhiteSpace(site.DefaultPaymentCollectionMethod)
                && !string.Equals(site.DefaultPaymentCollectionMethod, CollectionMethod.Automatic.Value,
                    StringComparison.OrdinalIgnoreCase)
                && CollectionMethod.TryGetKnownValue(site.DefaultPaymentCollectionMethod, out var known)
                && known is not null)
            {
                return known;
            }

            return CollectionMethod.Remittance;
        }

        return CollectionMethod.Invoice;
    }

    private async Task<Site> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        return response.Site;
    }

    private async Task<ProductFamily> EnsureFamilyAsync(CatalogBrand brand, CancellationToken cancellationToken)
    {
        var handle = $"brand-{brand.Id}";
        var existing = await FindFamilyByHandleAsync(handle, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        return await _converge.Once(
            $"family:{brand.Id}",
            token => FindFamilyByHandleAsync(handle, token),
            async token =>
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
                                Description = brand.Brand
                            }
                        }
                    },
                    cancellationToken: token);
                return response.ProductFamily
                    ?? throw new MaxioBillingException(502, "Maxio did not return the product family.");
            },
            cancellationToken);
    }

    private async Task<ProductFamily?> FindFamilyByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var response = await _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(),
            cancellationToken: cancellationToken);
        return response
            .Select(item => item.ProductFamily)
            .FirstOrDefault(family => string.Equals(family?.Handle, handle, StringComparison.Ordinal));
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: cancellationToken);
            return response.Product;
        }
        catch (ApiException<RawError> exception) when ((int)exception.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Product> ReadProductAsync(int productId, CancellationToken cancellationToken)
    {
        var response = await _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = productId },
            cancellationToken: cancellationToken);
        return response.Product;
    }

    private async Task<ProductPricePoint> ReadPricePointAsync(
        int productId, int pricePointId, CancellationToken cancellationToken)
    {
        var response = await _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(productId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            },
            cancellationToken: cancellationToken);
        return response.PricePoint;
    }

    private async Task<CurrencyPricesResponse?> FindCurrencyPricesAsync(
        int productId, int pricePointId, string currency, CancellationToken cancellationToken)
    {
        var pricePoint = await ReadPricePointAsync(productId, pricePointId, cancellationToken);
        var matching = pricePoint.CurrencyPrices?
            .Where(price => string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matching is null || matching.Count == 0)
        {
            return null;
        }

        return new CurrencyPricesResponse { CurrencyPrices = matching };
    }

    private static SubscriptionDto ToDto(Subscription subscription, bool requireBalance)
    {
        var balance = subscription.BalanceInCents;
        if (requireBalance && balance is null)
        {
            throw new MaxioBillingException(400,
                "Maxio did not report the subscription balance, so paid status cannot be determined.");
        }

        return new SubscriptionDto(
            subscription.Id ?? 0,
            subscription.State?.Value,
            balance is <= 0,
            balance,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CanceledAt);
    }

    private static PlanDto ToPlanDto(Product product) => new(
        product.Id ?? 0,
        product.Handle,
        product.Name,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value,
        product.ProductFamily?.Name ?? product.ProductFamily?.Handle);

    private static CurrencyPriceDto ToCurrencyDto(CurrencyPrice price) => new(
        price.Currency,
        price.Price,
        price.Role?.Value,
        price.ProductPricePointId);

    private static decimal ToDecimal(Quantity1? quantity)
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
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return 0;
    }

    private static (string FirstName, string LastName, string Email) SplitIdentity(string username)
    {
        var email = username.Contains('@') ? username : $"{username}@eshop.local";
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[^1] : "Shopper";
        return (firstName, lastName, email);
    }

    private static string BuildSubscriptionReference(string username, string planHandle)
    {
        var reference = $"eshop:{username}:{planHandle}";
        return reference.Length <= 255 ? reference : reference[..255];
    }

    private static string BuildPlanHandle(int brandId, string name, long priceInCents)
    {
        var slug = Slugify(name);
        var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes($"{brandId}:{name}:{priceInCents}")))
            .ToLowerInvariant()[..8];
        return $"plan-{slug}-{hash}";
    }

    private static string Slugify(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > 40)
        {
            slug = slug[..40].TrimEnd('-');
        }

        return string.IsNullOrWhiteSpace(slug) ? "plan" : slug;
    }

    private static async Task<T> ExecuteAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (MaxioBillingException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MaxioErrorMapper.Map(exception);
        }
    }
}
