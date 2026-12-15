using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The single integration boundary for Maxio Advanced Billing. It maps SDK failures onto
/// <see cref="MaxioBillingException"/> so endpoints can answer with a 4xx and a reason.
/// </summary>
public class MaxioBillingService
{
    private const int MaxPage = 50;
    private const int PageSize = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        IRepository<CatalogBrand> brandRepository,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
        _brandRepository = brandRepository;
        _logger = logger;
    }

    public CancellationToken RequestAborted =>
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MaxPage; page++)
        {
            var batch = await CallRaw(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize, IncludeArchived = false },
                cancellationToken: ct));

            foreach (var item in batch)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (batch.Count < PageSize)
            {
                truncated = false;
                break;
            }
        }

        return new PlanListResult { Plans = plans, Truncated = truncated };
    }

    public async Task<SubscriptionDto> SubscribeAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(400, "planHandle is required.");
        }

        var plans = await ListPlansAsync(ct);
        var plan = plans.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new MaxioBillingException(404, $"No plan with handle '{planHandle}' is available.");
        }

        var username = RequireUsername();
        var customer = await EnsureCustomerAsync(username, ct);
        var site = await ReadSiteAsync(ct);
        var reference = BuildSubscriptionReference(username, planHandle);

        var subscription = await _converge.Once(
            $"subscription:{reference}",
            token => TryReadSubscriptionByReferenceAsync(reference, token),
            async token =>
            {
                var collectionMethod = site.RelationshipInvoicingEnabled == true
                    ? CollectionMethod.Remittance
                    : CollectionMethod.Invoice;

                var response = await CallTyped<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customer.Id,
                                    Reference = reference,
                                    PaymentCollectionMethod = collectionMethod
                                }
                            }
                        },
                        cancellationToken: token),
                    e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

                return response.Subscription
                       ?? throw new MaxioBillingException(502, "Maxio did not return the created subscription.");
            },
            ct);

        if (!string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
        {
            var subscriptionId = subscription.Id
                                 ?? throw new MaxioBillingException(502,
                                     "Maxio did not return a subscription id.");
            var switched = await CallTyped<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                        }
                    },
                    cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);
            subscription = switched.Subscription ?? subscription;
        }

        _logger.LogInformation("Maxio subscription {SubscriptionId} is {State} for plan {PlanHandle}.",
            subscription.Id, subscription.State?.Value, plan.Handle);
        return MapSubscription(subscription);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var username = RequireUsername();
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        EnsureOwned(subscription, username);
        return MapSubscription(subscription);
    }

    public async Task<SubscriptionDto> PauseAsync(int subscriptionId, CancellationToken ct)
    {
        var username = RequireUsername();
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        EnsureOwned(subscription, username);

        if (subscription.State == SubscriptionState.OnHold)
        {
            return MapSubscription(subscription);
        }

        var response = await CallTyped<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new PauseRequest()
                },
                cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

        return MapSubscription(response.Subscription ?? subscription);
    }

    public async Task<SubscriptionDto> ResumeAsync(int subscriptionId, CancellationToken ct)
    {
        var username = RequireUsername();
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        EnsureOwned(subscription, username);

        if (subscription.State == SubscriptionState.Active || subscription.State == SubscriptionState.Trialing)
        {
            return MapSubscription(subscription);
        }

        if (subscription.State != SubscriptionState.OnHold)
        {
            throw new MaxioBillingException(422, "The subscription is not paused, so it cannot be resumed.");
        }

        var response = await CallTyped<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

        return MapSubscription(response.Subscription ?? subscription);
    }

    public async Task<SubscriptionDto> CancelAsync(int subscriptionId, CancellationToken ct)
    {
        var username = RequireUsername();
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        EnsureOwned(subscription, username);

        if (subscription.State == SubscriptionState.Canceled)
        {
            return MapSubscription(subscription);
        }

        var response = await CallTyped<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(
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
                cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var body) ? DescribeCancelError(body)
                : e.TryGetNoContent(out _) ? "The subscription was not found." : null);

        return MapSubscription(response.Subscription ?? subscription);
    }

    public async Task<SubscriptionDto> RestartAsync(int subscriptionId, CancellationToken ct)
    {
        var username = RequireUsername();
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        EnsureOwned(subscription, username);

        if (subscription.State == SubscriptionState.Active || subscription.State == SubscriptionState.Trialing)
        {
            return MapSubscription(subscription);
        }

        if (subscription.State != SubscriptionState.Canceled
            && subscription.State != SubscriptionState.Unpaid
            && subscription.State != SubscriptionState.TrialEnded
            && subscription.State != SubscriptionState.Expired)
        {
            throw new MaxioBillingException(422,
                "Only a canceled, unpaid, trial-ended or expired subscription can be restarted.");
        }

        var response = await CallTyped<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

        return MapSubscription(response.Subscription ?? subscription);
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(int subscriptionId, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(400, "planHandle is required.");
        }

        var username = RequireUsername();
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        EnsureOwned(subscription, username);

        var plans = await ListPlansAsync(ct);
        var plan = plans.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new MaxioBillingException(404, $"No plan with handle '{planHandle}' is available.");
        }

        if (string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
        {
            return MapSubscription(subscription);
        }

        var response = await CallTyped<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                    }
                },
                cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

        var updated = response.Subscription ?? await ReadSubscriptionAsync(subscriptionId, ct);
        _logger.LogInformation("Maxio subscription {SubscriptionId} switched to {PlanHandle}.",
            subscriptionId, plan.Handle);
        return MapSubscription(updated);
    }

    public async Task<UsageDayDto> GetUsageAsync(int subscriptionId, string date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var parsed))
        {
            throw new MaxioBillingException(400, "date must be in YYYY-MM-DD format.");
        }

        var username = RequireUsername();
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        EnsureOwned(subscription, username);

        var since = new DateTimeOffset(DateTime.SpecifyKind(parsed.Date, DateTimeKind.Utc));
        var until = since.AddDays(1);

        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct));

        var result = new UsageDayDto { Date = since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var item in components)
        {
            var component = item.Component;
            if (component is null || component.Kind != ComponentKind.MeteredComponent)
            {
                continue;
            }

            var componentId = component.ComponentId ?? component.Id;
            if (componentId is null)
            {
                continue;
            }

            decimal total = 0;
            var overage = 0;
            var truncated = false;

            for (var page = 1; page <= MaxPage; page++)
            {
                var usages = await CallRaw(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                        ComponentId = ComponentIdModel.Int(componentId.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: ct));

                foreach (var usageResponse in usages)
                {
                    total += ToDecimal(usageResponse.Usage.Quantity);
                    overage += usageResponse.Usage.OverageQuantity ?? 0;
                }

                if (usages.Count < PageSize)
                {
                    break;
                }

                if (page == MaxPage)
                {
                    truncated = true;
                }
            }

            result.Components.Add(new UsageComponentDto
            {
                ComponentId = componentId,
                ComponentHandle = component.ComponentHandle,
                Name = component.Name,
                UnitName = component.UnitName,
                Quantity = total,
                OverageQuantity = overage,
                Truncated = truncated
            });

            result.Truncated |= truncated;
        }

        return result;
    }

    public async Task<PlanDto> CreatePlanAsync(
        string name, long monthlyPriceInCents, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new MaxioBillingException(400, "name is required.");
        }

        if (monthlyPriceInCents < 0)
        {
            throw new MaxioBillingException(400, "monthlyPriceInCents cannot be negative.");
        }

        var brand = await _brandRepository.GetByIdAsync(brandId, ct);
        if (brand is null)
        {
            throw new MaxioBillingException(400, $"Brand {brandId} is not in the shop's catalog.");
        }

        var handle = BuildPlanHandle(name, brandId);

        var product = await _converge.Once(
            $"plan:{handle}",
            token => TryReadProductByHandleAsync(handle, token),
            async token =>
            {
                var family = await EnsureFamilyAsync(brand, token);
                var familyId = family.Id
                               ?? throw new MaxioBillingException(502, "Maxio did not return a product family id.");

                var response = await CallTyped<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(
                        new CreateProductRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name,
                                    Description = name,
                                    PriceInCents = monthlyPriceInCents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                    Handle = handle
                                }
                            }
                        },
                        cancellationToken: token),
                    e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

                return response.Product;
            },
            ct);

        _logger.LogInformation("Maxio plan {PlanHandle} created for brand {BrandId}.", handle, brandId);
        return MapPlan(product);
    }

    public async Task<CurrencyPriceDto> CreateCurrencyPriceAsync(
        int planId, string currency, int priceInCents, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new MaxioBillingException(400, "currency is required.");
        }

        if (priceInCents < 0)
        {
            throw new MaxioBillingException(400, "priceInCents cannot be negative.");
        }

        var site = await ReadSiteAsync(ct);
        var allowed = new List<string>();
        if (!string.IsNullOrWhiteSpace(site.Currency))
        {
            allowed.Add(site.Currency);
        }

        if (site.NonPrimaryCurrencies is not null)
        {
            allowed.AddRange(site.NonPrimaryCurrencies.Where(c => !string.IsNullOrWhiteSpace(c)));
        }

        if (!allowed.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MaxioBillingException(400,
                $"Currency '{currency}' is not configured on the Maxio site.");
        }

        var product = await ReadProductAsync(planId, ct);
        var pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
        if (pricePointId is null)
        {
            throw new MaxioBillingException(400, "The plan has no default price point to price.");
        }

        var pricePoint = await ReadPricePointAsync(planId, pricePointId.Value, false, ct);
        var hasTrial = pricePoint.TrialInterval is not null || (pricePoint.TrialPriceInCents ?? 0) != 0;
        var hasInitialCharge = (pricePoint.InitialChargeInCents ?? 0) != 0;
        if (hasTrial || hasInitialCharge)
        {
            throw new MaxioBillingException(400,
                "The plan's price point defines a trial or initial charge, so a single currency price " +
                "cannot price every role.");
        }

        var normalizedCurrency = currency.ToUpperInvariant();

        var price = await _converge.Once(
            $"currency-price:{pricePointId}:{normalizedCurrency}",
            async token =>
            {
                var current = await ReadPricePointAsync(planId, pricePointId.Value, true, token);
                return current.CurrencyPrices?.FirstOrDefault(cp =>
                    string.Equals(cp.Currency, normalizedCurrency, StringComparison.OrdinalIgnoreCase));
            },
            async token =>
            {
                var response = await CallTyped<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId.Value,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = normalizedCurrency,
                                        Price = priceInCents,
                                        Role = CurrencyPriceRole.Baseline
                                    }
                                }
                            }
                        },
                        cancellationToken: token),
                    e => e.TryGetErrorArrayMapResponse1(out var map) ? DescribeMap(map.Errors) : null);

                return response.CurrencyPrices.FirstOrDefault(cp =>
                           string.Equals(cp.Currency, normalizedCurrency, StringComparison.OrdinalIgnoreCase))
                       ?? response.CurrencyPrices.FirstOrDefault()
                       ?? throw new MaxioBillingException(502, "Maxio did not return the currency price.");
            },
            ct);

        return new CurrencyPriceDto
        {
            Id = price.Id,
            Currency = price.Currency,
            Price = price.Price,
            Role = price.Role?.Value,
            ProductPricePointId = price.ProductPricePointId
        };
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(
        int subscriptionId, DateTimeOffset nextBillingAt, CancellationToken ct)
    {
        var current = await ReadSubscriptionAsync(subscriptionId, ct);
        if (current.CurrentPeriodEndsAt == nextBillingAt)
        {
            return MapSubscription(current);
        }

        var response = await CallTyped<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { NextBillingAt = nextBillingAt }
                    }
                },
                cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

        var subscription = response.Subscription ?? await ReadSubscriptionAsync(subscriptionId, ct);
        return MapSubscription(subscription);
    }

    private async Task<Customer> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        return await _converge.Once(
            $"customer:{username}",
            token => TryReadCustomerAsync(username, token),
            async token =>
            {
                var user = await _userManager.FindByNameAsync(username);
                var email = user?.Email;
                if (string.IsNullOrWhiteSpace(email))
                {
                    email = username;
                }

                var at = username.IndexOf('@');
                var firstName = at > 0 ? username[..at] : username;
                if (string.IsNullOrWhiteSpace(firstName))
                {
                    firstName = "Shopper";
                }

                var response = await CallTyped<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = firstName,
                                    LastName = "Shopper",
                                    Email = email!,
                                    Reference = username
                                }
                            }
                        },
                        cancellationToken: token),
                    e => e.TryGetCustomerErrorResponse1(out var body) ? DescribeCustomerError(body) : null);

                return response.Customer;
            },
            ct);
    }

    private async Task<ProductFamily> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"brand-{brand.Id}";

        return await _converge.Once(
            $"family:{handle}",
            async token =>
            {
                var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(
                    new ListProductFamiliesRequest(), cancellationToken: token));
                return families
                    .Select(f => f.ProductFamily)
                    .FirstOrDefault(f => f is not null
                                         && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
            },
            async token =>
            {
                var response = await CallTyped<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(
                        new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily
                                {
                                    Name = brand.Brand,
                                    Handle = handle
                                }
                            }
                        },
                        cancellationToken: token),
                    e => e.TryGetErrorListResponse1(out var list) ? Join(list.Errors) : null);

                return response.ProductFamily
                       ?? throw new MaxioBillingException(502, "Maxio did not return the product family.");
            },
            ct);
    }

    private async Task<Customer?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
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
        catch (SdkTimeoutException ex)
        {
            throw FromTimeout(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw FromConnection(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw FromAuth(ex);
        }
    }

    private async Task<Subscription?> TryReadSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (
            ex.StatusCode == HttpStatusCode.NotFound || ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetRawError(out var raw) ? SafeBody(raw) : null;
            throw new MaxioBillingException(
                MapStatus((int)ex.StatusCode),
                string.IsNullOrWhiteSpace(detail) ? ex.Message : detail);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw FromTimeout(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw FromConnection(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw FromAuth(ex);
        }
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var response = await _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
            return response.Product;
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
        catch (SdkTimeoutException ex)
        {
            throw FromTimeout(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw FromConnection(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw FromAuth(ex);
        }
    }

    private Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct) =>
        CallRaw(async () =>
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return response.Subscription
                   ?? throw new MaxioBillingException(404, $"Subscription {subscriptionId} was not found.");
        });

    private Task<Site> ReadSiteAsync(CancellationToken ct) =>
        CallRaw(async () =>
        {
            var response = await _client.Sites.ReadSite(cancellationToken: ct);
            return response.Site;
        });

    private Task<Product> ReadProductAsync(int productId, CancellationToken ct) =>
        CallRaw(async () =>
        {
            var response = await _client.Products.ReadProduct(
                new ReadProductRequest { ProductId = productId }, cancellationToken: ct);
            return response.Product;
        });

    private Task<ProductPricePoint> ReadPricePointAsync(
        int productId, int pricePointId, bool includeCurrencyPrices, CancellationToken ct) =>
        CallRaw(async () =>
        {
            var response = await _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(productId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = includeCurrencyPrices ? true : null
                },
                cancellationToken: ct);
            return response.PricePoint;
        });

    private async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw FromRaw(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw FromTimeout(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw FromConnection(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw FromAuth(ex);
        }
    }

    private async Task<T> CallTyped<T, TError>(Func<Task<T>> call, Func<TError, string?> describe)
        where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            var detail = describe(ex.Error);
            if (string.IsNullOrWhiteSpace(detail) && ex.Error.TryGetRawError(out var raw))
            {
                detail = SafeBody(raw);
            }

            throw new MaxioBillingException(
                MapStatus((int)ex.StatusCode),
                string.IsNullOrWhiteSpace(detail) ? ex.Message : detail);
        }
        catch (ResponseDeserializationException ex)
        {
            throw FromDeserialization(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw FromTimeout(ex);
        }
        catch (SdkConnectionException ex)
        {
            throw FromConnection(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw FromAuth(ex);
        }
    }

    private string RequireUsername()
    {
        var username = _httpContextAccessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new MaxioBillingException(401, "The caller is not authenticated.");
        }

        return username;
    }

    private static void EnsureOwned(Subscription subscription, string username)
    {
        if (!string.Equals(subscription.Customer?.Reference, username, StringComparison.OrdinalIgnoreCase))
        {
            throw new MaxioBillingException(404, "Subscription not found.");
        }
    }

    private static PlanDto MapPlan(Product product) => new()
    {
        Id = product.Id ?? 0,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents ?? 0,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        ProductFamilyId = product.ProductFamily?.Id,
        ProductFamilyName = product.ProductFamily?.Name,
        Archived = product.ArchivedAt is not null
    };

    private static SubscriptionDto MapSubscription(Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        State = subscription.State?.Value,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        ProductId = subscription.Product?.Id,
        CustomerReference = subscription.Customer?.Reference,
        BalanceInCents = subscription.BalanceInCents ?? 0,
        CurrentBillingAmountInCents = subscription.CurrentBillingAmountInCents,
        Paid = (subscription.BalanceInCents ?? 0) <= 0,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CanceledAt = subscription.CanceledAt,
        OnHoldAt = subscription.OnHoldAt,
        AutomaticallyResumeAt = subscription.AutomaticallyResumeAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
        CreatedAt = subscription.CreatedAt
    };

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
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static string BuildSubscriptionReference(string username, string planHandle)
    {
        var reference = $"eshop-{Slug(username)}-{Slug(planHandle)}";
        return reference.Length <= 200 ? reference : reference[..200];
    }

    private static string BuildPlanHandle(string name, int brandId)
    {
        var slug = Slug(name);
        if (slug.Length == 0)
        {
            slug = "plan";
        }

        var handle = $"{slug}-b{brandId}";
        return handle.Length <= 60 ? handle : handle[..60];
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        var previousDash = false;
        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                previousDash = false;
            }
            else if (!previousDash && builder.Length > 0)
            {
                builder.Append('-');
                previousDash = true;
            }
        }

        return builder.ToString().Trim('-');
    }

    private static string? Join(IReadOnlyList<string>? errors) =>
        errors is null || errors.Count == 0 ? null : string.Join("; ", errors);

    private static string? DescribeCancelError(CancelSubscriptionErrorResponse body)
    {
        if (body.TryGetErrorListResponse1(out var list))
        {
            return Join(list.Errors);
        }

        if (body.TryGetSingleErrorResponse1(out var single))
        {
            return single.Error;
        }

        return null;
    }

    private static string? DescribeCustomerError(CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
        {
            return null;
        }

        return body.Errors.TryGetListOfString(out var list) ? Join(list) : null;
    }

    private static string? DescribeMap(IReadOnlyDictionary<string, JsonElement>? errors)
    {
        if (errors is null || errors.Count == 0)
        {
            return null;
        }

        return string.Join("; ", errors.Select(pair => $"{pair.Key}: {pair.Value}"));
    }

    private static string? SafeBody(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString()?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return text.Length <= 1000 ? text : text[..1000];
        }
        catch
        {
            return null;
        }
    }

    private static int MapStatus(int status) => status switch
    {
        400 => 400,
        401 => 502,
        403 => 502,
        404 => 404,
        409 => 409,
        422 => 422,
        429 => 503,
        >= 500 => 502,
        _ => status >= 400 ? status : 502
    };

    private static MaxioBillingException FromRaw(ApiException<RawError> ex)
    {
        var detail = SafeBody(ex.Error);
        return new MaxioBillingException(
            MapStatus((int)ex.StatusCode),
            string.IsNullOrWhiteSpace(detail) ? ex.Message : detail);
    }

    private static MaxioBillingException FromDeserialization(ResponseDeserializationException ex) =>
        new(
            (int)ex.StatusCode is >= 200 and < 300 ? 502 : MapStatus((int)ex.StatusCode),
            "Maxio returned a response that could not be processed.");

    private static MaxioBillingException FromTimeout(SdkTimeoutException ex) =>
        new(504, $"Maxio did not answer within {ex.Timeout}.");

    private static MaxioBillingException FromConnection(SdkConnectionException ex) =>
        new(502, "Maxio could not be reached.");

    private static MaxioBillingException FromAuth(AuthSchemeException ex) =>
        new(502, "Maxio rejected the configured credentials.");
}
