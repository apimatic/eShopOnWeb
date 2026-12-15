using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The application's boundary around the Maxio Advanced Billing SDK. It owns the total
/// call budget, the provider-error translation and the converge-on-key write handling.
/// </summary>
public sealed class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IRepository<CatalogBrand> brands,
        IHttpContextAccessor httpContextAccessor,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    private CancellationToken RequestAborted =>
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

    private CancellationTokenSource ReadBudget()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(RequestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private CancellationTokenSource WriteBudget()
    {
        var cts = new CancellationTokenSource(Budget);
        return cts;
    }

    private string CurrentShopper()
    {
        var name = _httpContextAccessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(401, "A signed-in shopper is required.");
        }

        return name!;
    }

    public Task<PlanListDto> ListPlansAsync() =>
        ExecuteAsync(async () =>
        {
            using var cts = ReadBudget();
            var (products, truncated) = await ListAllProductsAsync(cts.Token);
            return new PlanListDto
            {
                Plans = products.Select(ToPlanDto).ToList(),
                Truncated = truncated
            };
        });

    public Task<SubscriptionDto> SubscribeAsync(string? planHandle) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                throw new BillingException(400, "planHandle is required.");
            }

            var shopper = CurrentShopper();
            using var cts = WriteBudget();

            var (products, _) = await ListAllProductsAsync(cts.Token);
            var plan = products.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (plan is null)
            {
                throw new BillingException(404, $"Plan '{planHandle}' was not found.");
            }

            var handle = plan.Handle ?? planHandle!;
            var customer = await EnsureCustomerAsync(shopper, cts.Token);
            var customerId = customer.Id
                ?? throw new BillingException(502, "The billing provider did not return a customer id.");

            var reference = $"{shopper}:{handle}";
            return await _converge.Once(
                $"subscription:{reference}",
                token => TryFindSubscriptionDtoAsync(reference, token),
                async token =>
                {
                    var subscription = await CreateSubscriptionWithFallbackAsync(customerId, handle, reference, token);
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} for {Shopper} on {PlanHandle}.",
                        subscription.Id, shopper, handle);
                    return ToDto(subscription);
                },
                cts.Token);
        });

    public Task<SubscriptionDto> GetSubscriptionAsync(int subscriptionId) =>
        ExecuteAsync(async () =>
        {
            var shopper = CurrentShopper();
            using var cts = ReadBudget();
            var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, cts.Token);
            return ToDto(subscription);
        });

    public Task<SubscriptionDto> PauseAsync(int subscriptionId) =>
        ExecuteAsync(async () =>
        {
            var shopper = CurrentShopper();
            using var cts = WriteBudget();
            return await _converge.Once(
                $"pause:{subscriptionId}",
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    return IsOnHold(subscription) ? ToDto(subscription) : null;
                },
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    if (IsOnHold(subscription))
                    {
                        return ToDto(subscription);
                    }

                    var response = await _client.SubscriptionStatus.PauseSubscription(
                        new PauseSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new PauseRequest()
                        },
                        cancellationToken: token);

                    return ToDto(RequireSubscription(response));
                },
                cts.Token);
        });

    public Task<SubscriptionDto> ResumeAsync(int subscriptionId) =>
        ExecuteAsync(async () =>
        {
            var shopper = CurrentShopper();
            using var cts = WriteBudget();
            return await _converge.Once(
                $"resume:{subscriptionId}",
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    return IsOnHold(subscription) ? null : ToDto(subscription);
                },
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    if (!IsOnHold(subscription))
                    {
                        return ToDto(subscription);
                    }

                    var response = await _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: token);

                    return ToDto(RequireSubscription(response));
                },
                cts.Token);
        });

    public Task<SubscriptionDto> CancelAsync(int subscriptionId) =>
        ExecuteAsync(async () =>
        {
            var shopper = CurrentShopper();
            using var cts = WriteBudget();
            return await _converge.Once(
                $"cancel:{subscriptionId}",
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    return IsCanceled(subscription) ? ToDto(subscription) : null;
                },
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    if (IsCanceled(subscription))
                    {
                        return ToDto(subscription);
                    }

                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest
                            {
                                Subscription = new CancellationOptions
                                {
                                    CancellationMessage = "Canceled by shopper"
                                }
                            }
                        },
                        cancellationToken: token);

                    return ToDto(RequireSubscription(response));
                },
                cts.Token);
        });

    public Task<SubscriptionDto> RestartAsync(int subscriptionId) =>
        ExecuteAsync(async () =>
        {
            var shopper = CurrentShopper();
            using var cts = WriteBudget();
            return await _converge.Once(
                $"restart:{subscriptionId}",
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    return IsLive(subscription) ? ToDto(subscription) : null;
                },
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    if (IsLive(subscription))
                    {
                        return ToDto(subscription);
                    }

                    var response = await _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                        cancellationToken: token);

                    return ToDto(RequireSubscription(response));
                },
                cts.Token);
        });

    public Task<SubscriptionDto> SwitchPlanAsync(int subscriptionId, string? planHandle) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                throw new BillingException(400, "planHandle is required.");
            }

            var shopper = CurrentShopper();
            using var cts = WriteBudget();

            var (products, _) = await ListAllProductsAsync(cts.Token);
            var plan = products.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (plan is null)
            {
                throw new BillingException(404, $"Plan '{planHandle}' was not found.");
            }

            var handle = plan.Handle ?? planHandle!;
            return await _converge.Once(
                $"switch:{subscriptionId}:{handle}",
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    return string.Equals(subscription.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)
                        ? ToDto(subscription)
                        : null;
                },
                async token =>
                {
                    var subscription = await ReadOwnedSubscriptionAsync(shopper, subscriptionId, token);
                    if (string.Equals(subscription.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
                    {
                        return ToDto(subscription);
                    }

                    subscription = await MakeMigratableAsync(shopper, subscription, token);

                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = handle,
                                    PreservePeriod = true,
                                    IncludeTrial = false,
                                    IncludeInitialCharge = false,
                                    IncludeCoupons = true
                                }
                            }
                        },
                        cancellationToken: token);

                    _logger.LogInformation("Migrated Maxio subscription {SubscriptionId} to {PlanHandle}.",
                        subscriptionId, handle);
                    return ToDto(RequireSubscription(response));
                },
                cts.Token);
        });

    public Task<UsageDto> GetUsageAsync(int subscriptionId, DateOnly date) =>
        ExecuteAsync(async () =>
        {
            var shopper = CurrentShopper();
            using var cts = ReadBudget();

            await ReadOwnedSubscriptionAsync(shopper, subscriptionId, cts.Token);

            var components = await ListMeteredComponentsAsync(subscriptionId, cts.Token);
            var result = new UsageDto { Date = date };
            var truncated = false;

            foreach (var component in components)
            {
                if (component.ComponentId is not int componentId)
                {
                    continue;
                }

                var (usages, componentTruncated) = await ListUsagesForDayAsync(
                    subscriptionId, componentId, date, cts.Token);
                truncated |= componentTruncated;

                var componentDto = new UsageComponentDto
                {
                    ComponentId = componentId,
                    Name = component.Name,
                    UnitName = component.UnitName
                };

                foreach (var usage in usages)
                {
                    var quantity = ParseQuantity(usage.Quantity);
                    componentDto.Quantity += quantity;
                    componentDto.Usages.Add(new UsageRecordDto
                    {
                        Id = usage.Id,
                        Quantity = quantity,
                        Memo = usage.Memo,
                        CreatedAt = usage.CreatedAt
                    });
                }

                result.TotalQuantity += componentDto.Quantity;
                result.Components.Add(componentDto);
            }

            result.Truncated = truncated;
            return result;
        });

    public Task<PlanDto> CreatePlanAsync(int? brandId, string? brandName, string? name, decimal monthlyPrice) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new BillingException(400, "name is required.");
            }

            if (monthlyPrice < 0)
            {
                throw new BillingException(400, "monthlyPrice must be zero or greater.");
            }

            var brand = await ResolveBrandAsync(brandId, brandName);
            using var cts = WriteBudget();

            var family = await EnsureFamilyAsync(brand, cts.Token);
            var familyId = family.Id
                ?? throw new BillingException(502, "The billing provider did not return a product family id.");

            var handle = BuildPlanHandle(brand.Id, name!);
            var product = await _converge.Once(
                $"product:{handle}",
                token => TryReadProductByHandleAsync(handle, token),
                async token =>
                {
                    try
                    {
                        var response = await _client.Products.CreateProduct(
                            new CreateProductRequest
                            {
                                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                                Body = new CreateOrUpdateProductRequest
                                {
                                    Product = new CreateOrUpdateProduct
                                    {
                                        Name = name!,
                                        Description = name!,
                                        PriceInCents = ToCents(monthlyPrice),
                                        Interval = 1,
                                        IntervalUnit = IntervalUnit.Month,
                                        Handle = handle
                                    }
                                }
                            },
                            cancellationToken: token);

                        return response.Product;
                    }
                    catch (ApiException<CreateProductError> ex)
                    {
                        throw Map(ex, ex.Error.TryGetErrorListResponse1(out var errors)
                            ? JoinErrors(errors)
                            : null);
                    }
                },
                cts.Token);

            return ToPlanDto(product);
        });

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal price) =>
        ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(currency))
            {
                throw new BillingException(400, "currency is required.");
            }

            if (price < 0)
            {
                throw new BillingException(400, "price must be zero or greater.");
            }

            using var cts = WriteBudget();
            var product = await ReadProductAsync(planId, cts.Token);
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(400, "The plan has no default price point to price in another currency.");

            var normalized = currency!.Trim().ToUpperInvariant();
            var cents = ToCents(price);

            return await _converge.Once(
                $"currencyprice:{pricePointId}:{normalized}:baseline",
                token => TryFindCurrencyPriceAsync(planId, pricePointId, normalized, token),
                async token =>
                {
                    try
                    {
                        var response = await _client.ProductPricePoints.CreateProductCurrencyPrices(
                            new CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                                    {
                                        new()
                                        {
                                            Currency = normalized,
                                            Price = cents,
                                            Role = CurrencyPriceRole.Baseline
                                        }
                                    }
                                }
                            },
                            cancellationToken: token);

                        var match = response.CurrencyPrices.FirstOrDefault(cp =>
                            string.Equals(cp.Currency, normalized, StringComparison.OrdinalIgnoreCase)
                            && cp.Role == CurrencyPriceRole.Baseline)
                            ?? response.CurrencyPrices.FirstOrDefault();

                        return new CurrencyPriceDto
                        {
                            ProductId = planId,
                            ProductPricePointId = pricePointId,
                            Currency = match?.Currency ?? normalized,
                            Price = match?.Price ?? cents / 100.0,
                            Role = match?.Role?.Value ?? CurrencyPriceRole.Baseline.Value
                        };
                    }
                    catch (ApiException<CreateProductCurrencyPricesError> ex)
                    {
                        throw Map(ex, ex.Error.TryGetErrorArrayMapResponse1(out var errors)
                            ? Describe(errors)
                            : null);
                    }
                },
                cts.Token);
        });

    public Task<SubscriptionDto> SetNextBillingDateAsync(int subscriptionId, DateTimeOffset nextBillingDate) =>
        ExecuteAsync(async () =>
        {
            using var cts = WriteBudget();
            return await _converge.Once(
                $"nextbilling:{subscriptionId}:{nextBillingDate:yyyy-MM-dd}",
                async token =>
                {
                    var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                    return SameDate(subscription.CurrentPeriodEndsAt, nextBillingDate)
                        ? ToDto(subscription)
                        : null;
                },
                async token =>
                {
                    var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                    if (SameDate(subscription.CurrentPeriodEndsAt, nextBillingDate))
                    {
                        return ToDto(subscription);
                    }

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
                            cancellationToken: token);

                        _logger.LogInformation("Set next billing date for Maxio subscription {SubscriptionId} to {Date}.",
                            subscriptionId, nextBillingDate);
                        return ToDto(RequireSubscription(response));
                    }
                    catch (ApiException<UpdateSubscriptionError> ex)
                    {
                        throw Map(ex, ex.Error.TryGetErrorListResponse1(out var errors)
                            ? JoinErrors(errors)
                            : null);
                    }
                },
                cts.Token);
        });

    private async Task<Subscription> CreateSubscriptionWithFallbackAsync(
        int customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await CreateSubscriptionAsync(
                customerId, planHandle, reference, CollectionMethod.Remittance, cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (IsCollectionMethodError(ex))
        {
            try
            {
                return await CreateSubscriptionAsync(
                    customerId, planHandle, reference, CollectionMethod.Invoice, cancellationToken);
            }
            catch (ApiException<CreateSubscriptionError> invoiceEx)
            {
                throw Map(invoiceEx, Describe(invoiceEx));
            }
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Map(ex, Describe(ex));
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        int customerId, string planHandle, string reference, CollectionMethod collectionMethod,
        CancellationToken cancellationToken)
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
                        Reference = reference,
                        PaymentCollectionMethod = collectionMethod
                    }
                }
            },
            cancellationToken: cancellationToken);

        return RequireSubscription(response);
    }

    private async Task<Customer> EnsureCustomerAsync(string shopper, CancellationToken cancellationToken) =>
        await _converge.Once(
            $"customer:{shopper}",
            token => TryReadCustomerAsync(shopper, token),
            async token =>
            {
                try
                {
                    var response = await _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = DeriveFirstName(shopper),
                                    LastName = "Shopper",
                                    Email = DeriveEmail(shopper),
                                    Reference = shopper
                                }
                            }
                        },
                        cancellationToken: token);

                    return response.Customer;
                }
                catch (ApiException<CreateCustomerError> ex)
                {
                    throw Map(ex, ex.Error.TryGetCustomerErrorResponse1(out var errors)
                        ? errors.ToString()
                        : null);
                }
            },
            cancellationToken);

    private async Task<Customer?> TryReadCustomerAsync(string shopper, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<SubscriptionDto?> TryFindSubscriptionDtoAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription is { } subscription ? ToDto(subscription) : null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription> ReadOwnedSubscriptionAsync(
        string shopper, int subscriptionId, CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionAsync(subscriptionId, cancellationToken);
        var owner = subscription.Customer?.Reference;
        if (!string.Equals(owner, shopper, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
        }

        return subscription;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);
            return RequireSubscription(response);
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
        }
    }

    private async Task<Subscription> MakeMigratableAsync(
        string shopper, Subscription subscription, CancellationToken cancellationToken)
    {
        if (IsCanceled(subscription))
        {
            var response = await _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = subscription.Id!.Value
                },
                cancellationToken: cancellationToken);
            subscription = RequireSubscription(response);
        }

        if (IsOnHold(subscription))
        {
            var response = await _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = subscription.Id!.Value },
                cancellationToken: cancellationToken);
            subscription = RequireSubscription(response);
        }

        return subscription;
    }

    private async Task<Product> ReadProductAsync(int productId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Products.ReadProduct(
                new ReadProductRequest { ProductId = productId },
                cancellationToken: cancellationToken);
            return response.Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Plan {productId} was not found.");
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
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<ProductFamily> EnsureFamilyAsync(
        CatalogBrand brand, CancellationToken cancellationToken)
    {
        var handle = $"brand-{brand.Id}";
        return await _converge.Once(
            $"family:{brand.Id}",
            async token => (await ListFamiliesAsync(token))
                .FirstOrDefault(f => string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase)),
            async token =>
            {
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
                                    Description = brand.Brand
                                }
                            }
                        },
                        cancellationToken: token);

                    return response.ProductFamily
                        ?? throw new BillingException(502, "The billing provider did not return a product family.");
                }
                catch (ApiException<CreateProductFamilyError> ex)
                {
                    throw Map(ex, ex.Error.TryGetErrorListResponse1(out var errors)
                        ? JoinErrors(errors)
                        : null);
                }
            },
            cancellationToken);
    }

    private async Task<IReadOnlyList<ProductFamily>> ListFamiliesAsync(CancellationToken cancellationToken)
    {
        var response = await _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(),
            cancellationToken: cancellationToken);

        return response
            .Select(item => item.ProductFamily)
            .Where(family => family is not null)
            .Select(family => family!)
            .ToList();
    }

    private async Task<(List<Product> Products, bool Truncated)> ListAllProductsAsync(
        CancellationToken cancellationToken)
    {
        var products = new List<Product>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: cancellationToken);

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

    private async Task<IReadOnlyList<SubscriptionComponent>> ListMeteredComponentsAsync(
        int subscriptionId, CancellationToken cancellationToken)
    {
        var response = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
            cancellationToken: cancellationToken);

        return response
            .Select(item => item.Component)
            .Where(component => component is not null && component.Kind == ComponentKind.MeteredComponent)
            .Select(component => component!)
            .ToList();
    }

    private async Task<(List<Usage> Usages, bool Truncated)> ListUsagesForDayAsync(
        int subscriptionId, int componentId, DateOnly date, CancellationToken cancellationToken)
    {
        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var usages = new List<Usage>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.SubscriptionComponents.ListUsages(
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

            foreach (var item in response)
            {
                usages.Add(item.Usage);
            }

            if (response.Count < PageSize)
            {
                return (usages, false);
            }
        }

        return (usages, true);
    }

    private async Task<CurrencyPriceDto?> TryFindCurrencyPriceAsync(
        int productId, int pricePointId, string currency, CancellationToken cancellationToken)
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

            var match = response.PricePoint.CurrencyPrices?.FirstOrDefault(cp =>
                string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase)
                && cp.Role == CurrencyPriceRole.Baseline);

            if (match is null)
            {
                return null;
            }

            return new CurrencyPriceDto
            {
                ProductId = productId,
                ProductPricePointId = pricePointId,
                Currency = match.Currency,
                Price = match.Price,
                Role = match.Role?.Value
            };
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<CatalogBrand> ResolveBrandAsync(int? brandId, string? brandName)
    {
        CatalogBrand? brand = null;

        if (brandId is int id)
        {
            brand = await _brands.GetByIdAsync(id);
        }

        if (brand is null && !string.IsNullOrWhiteSpace(brandName))
        {
            var brands = await _brands.ListAsync();
            brand = brands.FirstOrDefault(candidate =>
                string.Equals(candidate.Brand, brandName, StringComparison.OrdinalIgnoreCase));
        }

        return brand
            ?? throw new BillingException(400, "brandId or brand must identify one of the shop's catalog brands.");
    }

    private static Subscription RequireSubscription(SubscriptionResponse response) =>
        response.Subscription
        ?? throw new BillingException(502, "The billing provider did not return a subscription.");

    private static bool IsOnHold(Subscription subscription) =>
        subscription.State == SubscriptionState.OnHold;

    private static bool IsCanceled(Subscription subscription) =>
        subscription.State == SubscriptionState.Canceled;

    private static bool IsLive(Subscription subscription) =>
        subscription.State == SubscriptionState.Active || subscription.State == SubscriptionState.Trialing;

    private static bool SameDate(DateTimeOffset? value, DateTimeOffset expected) =>
        value is { } actual && actual.UtcDateTime.Date == expected.UtcDateTime.Date;

    private static PlanDto ToPlanDto(Product product) => new()
    {
        Id = product.Id ?? 0,
        Handle = product.Handle,
        Name = product.Name,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        ProductFamilyId = product.ProductFamily?.Id,
        ProductFamilyName = product.ProductFamily?.Name,
        DefaultProductPricePointId = product.DefaultProductPricePointId
    };

    private static SubscriptionDto ToDto(Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        State = subscription.State?.Value,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        BalanceInCents = subscription.BalanceInCents,
        Paid = (subscription.BalanceInCents ?? 0) <= 0,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        Currency = subscription.Currency
    };

    private static decimal ParseQuantity(Quantity1? quantity)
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

    private static bool IsCollectionMethodError(ApiException<CreateSubscriptionError> exception) =>
        exception.Error.TryGetErrorListResponse1(out var errors)
        && errors.Errors.Any(error =>
            error.Contains("payment collection", StringComparison.OrdinalIgnoreCase)
            || error.Contains("collection method", StringComparison.OrdinalIgnoreCase)
            || error.Contains("architecture", StringComparison.OrdinalIgnoreCase));

    private static string? Describe(ApiException<CreateSubscriptionError> exception) =>
        exception.Error.TryGetErrorListResponse1(out var errors) ? JoinErrors(errors) : null;

    private static string? JoinErrors(ErrorListResponse1? errors) =>
        errors is null ? null : string.Join("; ", errors.Errors.Where(error => !string.IsNullOrWhiteSpace(error)));

    private static string? Describe(ErrorArrayMapResponse1? errors) =>
        errors?.Errors is null
            ? null
            : string.Join("; ", errors.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));

    private static string? SafeRaw(RawError? error)
    {
        if (error is null)
        {
            return null;
        }

        try
        {
            var text = error.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static BillingException Map(ApiException exception, string? detail)
    {
        var status = (int)exception.StatusCode;
        var message = string.IsNullOrWhiteSpace(detail) ? exception.Message : detail!;
        var mapped = status switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 400 and < 500 => status,
            _ => 502
        };

        return new BillingException(mapped, message, exception);
    }

    private static BillingException Map(ResponseDeserializationException exception)
    {
        var status = (int)exception.StatusCode;
        var mapped = status is >= 400 and < 500 ? status : 502;
        return new BillingException(mapped,
            "The billing provider returned a response the app could not process.", exception);
    }

    private static BillingException Map(SdkTimeoutException exception) =>
        new(504, "The billing provider did not answer in time.", exception);

    private static BillingException Map(SdkConnectionException exception) =>
        new(502, "The billing provider could not be reached.", exception);

    private static BillingException Map(AuthSchemeException exception) =>
        new(502, "The billing provider credentials are missing or rejected.", exception);

    private static BillingException Map(SdkException exception) =>
        new(502, "The billing provider request failed.", exception);

    private async Task<T> ExecuteAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            throw Map(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw Map(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw Map(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Map(ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(ex, SafeRaw(ex.Error));
        }
        catch (ApiException ex)
        {
            throw Map(ex, null);
        }
        catch (SdkException ex)
        {
            throw Map(ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
    }

    private static int ToCents(decimal amount)
    {
        var cents = decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents < 0 || cents > int.MaxValue)
        {
            throw new BillingException(400, "price is out of range.");
        }

        return (int)cents;
    }

    private static string BuildPlanHandle(int brandId, string name)
    {
        var slug = Slug(name);
        if (slug.Length > 40)
        {
            slug = slug[..40].Trim('-');
        }

        if (slug.Length == 0)
        {
            slug = "plan";
        }

        return $"eshop-{brandId}-{slug}";
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
            else if (builder.Length > 0 && builder[builder.Length - 1] != '-')
            {
                builder.Append('-');
            }
        }

        return builder.ToString().Trim('-');
    }

    private static string DeriveFirstName(string shopper)
    {
        var localPart = shopper.Split('@')[0];
        var first = localPart.Split('.', '_', '-').FirstOrDefault(part => !string.IsNullOrWhiteSpace(part));
        return string.IsNullOrWhiteSpace(first) ? "Shopper" : first;
    }

    private static string DeriveEmail(string shopper) =>
        shopper.Contains('@') ? shopper : $"{shopper}@example.com";
}
