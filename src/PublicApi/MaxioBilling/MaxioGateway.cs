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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// The one place that talks to Maxio: builds request records, settles repeats against the
/// provider's own record, and translates provider failures into an HTTP status plus reason.
/// </summary>
public sealed class MaxioGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly ILogger<MaxioGateway> _logger;
    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private Site? _site;

    public MaxioGateway(MaxioAdvancedBillingClient client, Converge converge, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _converge = converge;
        _logger = logger;
    }

    public async Task<Site> GetSiteAsync(CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        if (_site is not null)
        {
            return _site;
        }

        await _siteLock.WaitAsync(cancellationToken);
        try
        {
            if (_site is not null)
            {
                return _site;
            }

            try
            {
                var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
                _site = response.Site;
                return _site;
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex, "Could not read the Maxio site.");
            }
            catch (SdkException ex)
            {
                throw TranslateTransport(ex);
            }
        }
        finally
        {
            _siteLock.Release();
        }
    }

    public async Task<PagedResult<PlanInfo>> ListPlansAsync(
        IReadOnlyList<CatalogBrand> brands,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        var products = await ListAllProductsAsync(cancellationToken);
        var plans = new List<PlanInfo>();

        foreach (var response in products.Items)
        {
            var product = response.Product;
            if (product.ArchivedAt is not null || product.Id is null || string.IsNullOrWhiteSpace(product.Handle))
            {
                continue;
            }

            var brand = brands.FirstOrDefault(candidate => FamilyMatchesBrand(product.ProductFamily, candidate));

            plans.Add(new PlanInfo(
                product.Id.Value,
                product.Handle!,
                product.Name ?? product.Handle!,
                product.Description,
                product.PriceInCents ?? 0,
                product.Interval,
                product.IntervalUnit?.Value,
                brand?.Id ?? 0,
                brand?.Brand ?? product.ProductFamily?.Name ?? "Unbranded"));
        }

        return new PagedResult<PlanInfo>(plans, products.Truncated);
    }

    public async Task<PlanInfo> RequirePlanAsync(
        string handle,
        IReadOnlyList<CatalogBrand> brands,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw MaxioBillingException.BadRequest("A plan handle is required.");
        }

        var plans = await ListPlansAsync(brands, cancellationToken);
        var plan = plans.Items.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw MaxioBillingException.BadRequest($"Unknown plan handle '{handle}'.");
    }

    public async Task<PlanInfo> RequirePlanByIdAsync(
        int productId,
        IReadOnlyList<CatalogBrand> brands,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        var plans = await ListPlansAsync(brands, cancellationToken);
        var plan = plans.Items.FirstOrDefault(p => p.ProductId == productId);
        return plan ?? throw MaxioBillingException.NotFound($"Plan {productId} was not found.");
    }

    public async Task<Customer> ResolveCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw MaxioBillingException.BadRequest("The signed-in shopper has no identity.");
        }

        return await _converge.Once(
            $"customer:{userName}",
            find: token => TryReadCustomerAsync(userName, token),
            write: token => CreateCustomerAsync(userName, token),
            cancellationToken);
    }

    public async Task<Subscription> GetOwnedSubscriptionAsync(
        string userName,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        await EnsureOwnedAsync(userName, subscriptionId, cancellationToken);
        return await ReadSubscriptionAsync(subscriptionId, cancellationToken);
    }

    public async Task EnsureOwnedAsync(string userName, int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        var customer = await ResolveCustomerAsync(userName, cancellationToken);
        if (customer.Id is null)
        {
            throw new MaxioBillingException(502, "Maxio returned a customer without an id.");
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customer.Id.Value, cancellationToken);
        if (subscriptions.All(s => s.Id != subscriptionId))
        {
            throw MaxioBillingException.NotFound($"Subscription {subscriptionId} was not found for the current shopper.");
        }
    }

    public async Task<Subscription> SubscribeAsync(
        string userName,
        PlanInfo plan,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        var customer = await ResolveCustomerAsync(userName, cancellationToken);
        var reference = $"{userName}:{plan.Handle}";
        var collectionMethod = await GetCardlessCollectionMethodAsync(cancellationToken);

        return await _converge.Once(
            $"subscription:{reference}",
            find: token => FindSubscriptionByReferenceAsync(reference, token),
            write: async token =>
            {
                try
                {
                    var response = await _client.Subscriptions.CreateSubscription(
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
                        cancellationToken: token);

                    return response.Subscription
                           ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not create the subscription.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<Subscription> PauseAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        return await _converge.Once(
            $"pause:{subscriptionId}",
            find: async token =>
            {
                var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                return subscription.State == SubscriptionState.OnHold ? subscription : null;
            },
            write: async token =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.PauseSubscription(
                        new PauseSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new PauseRequest()
                        },
                        cancellationToken: token);

                    return response.Subscription
                           ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
                }
                catch (ApiException<PauseSubscriptionError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not pause the subscription.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<Subscription> ResumeAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        return await _converge.Once(
            $"resume:{subscriptionId}",
            find: async token =>
            {
                var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                return IsLive(subscription.State) ? subscription : null;
            },
            write: async token =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: token);

                    return response.Subscription
                           ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
                }
                catch (ApiException<ResumeSubscriptionError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not resume the subscription.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<Subscription> CancelAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        return await _converge.Once(
            $"cancel:{subscriptionId}",
            find: async token =>
            {
                var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                return subscription.State == SubscriptionState.Canceled ? subscription : null;
            },
            write: async token =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: token);

                    return response.Subscription
                           ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    var detail = ex.Error.TryGetCancelSubscriptionErrorResponse(out var body) ? Describe(body) : null;
                    throw Translate(ex, "Could not cancel the subscription.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<Subscription> RestartAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        return await _converge.Once(
            $"restart:{subscriptionId}",
            find: async token =>
            {
                var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                return IsLive(subscription.State) ? subscription : null;
            },
            write: async token =>
            {
                try
                {
                    var response = await _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                        cancellationToken: token);

                    return response.Subscription
                           ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
                }
                catch (ApiException<ReactivateSubscriptionError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not restart the subscription.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<Subscription> SwitchPlanAsync(
        int subscriptionId,
        string targetHandle,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        return await _converge.Once(
            $"switch:{subscriptionId}:{targetHandle}",
            find: async token =>
            {
                var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                return string.Equals(subscription.Product?.Handle, targetHandle, StringComparison.OrdinalIgnoreCase)
                    ? subscription
                    : null;
            },
            write: async token =>
            {
                try
                {
                    var response = await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = targetHandle }
                            }
                        },
                        cancellationToken: token);

                    return response.Subscription
                           ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
                }
                catch (ApiException<UpdateSubscriptionError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not switch the subscription's plan.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<Subscription> SetNextBillingDateAsync(
        int subscriptionId,
        DateTimeOffset date,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        return await _converge.Once(
            $"nextbilling:{subscriptionId}:{date:yyyy-MM-dd}",
            find: async token =>
            {
                var subscription = await ReadSubscriptionAsync(subscriptionId, token);
                return SameDay(subscription.CurrentPeriodEndsAt, date) ? subscription : null;
            },
            write: async token =>
            {
                try
                {
                    var response = await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { NextBillingAt = date }
                            }
                        },
                        cancellationToken: token);

                    return response.Subscription
                           ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
                }
                catch (ApiException<UpdateSubscriptionError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not update the next billing date.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<Product> CreatePlanAsync(
        CatalogBrand brand,
        string name,
        decimal monthlyPrice,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw MaxioBillingException.BadRequest("A plan name is required.");
        }

        if (monthlyPrice < 0)
        {
            throw MaxioBillingException.BadRequest("The monthly price cannot be negative.");
        }

        var handle = Slug(name);
        var cents = (long)Math.Round(monthlyPrice * 100m, MidpointRounding.AwayFromZero);
        var family = await GetOrCreateFamilyAsync(brand, cancellationToken);

        return await _converge.Once(
            $"product:{handle}",
            find: token => FindProductByHandleAsync(handle, token),
            write: async token =>
            {
                try
                {
                    var response = await _client.Products.CreateProduct(
                        new CreateProductRequest
                        {
                            ProductFamilyId = family.Id?.ToString(CultureInfo.InvariantCulture) ?? $"handle:{family.Handle}",
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name.Trim(),
                                    Handle = handle,
                                    Description = name.Trim(),
                                    PriceInCents = cents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month
                                }
                            }
                        },
                        cancellationToken: token);

                    return response.Product;
                }
                catch (ApiException<CreateProductError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not create the plan.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<CurrencyPrice> AddCurrencyPriceAsync(
        PlanInfo plan,
        string currency,
        decimal price,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw MaxioBillingException.BadRequest("A currency code is required.");
        }

        if (price < 0)
        {
            throw MaxioBillingException.BadRequest("The price cannot be negative.");
        }

        var normalized = currency.Trim().ToUpperInvariant();
        var site = await GetSiteAsync(cancellationToken);
        if (string.Equals(site.Currency, normalized, StringComparison.OrdinalIgnoreCase))
        {
            throw MaxioBillingException.BadRequest(
                $"'{normalized}' is the site's primary currency; choose another currency.");
        }

        var configured = new List<string>();
        if (!string.IsNullOrWhiteSpace(site.Currency))
        {
            configured.Add(site.Currency!);
        }

        if (site.NonPrimaryCurrencies is not null)
        {
            configured.AddRange(site.NonPrimaryCurrencies);
        }

        if (!configured.Any(c => string.Equals(c, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw MaxioBillingException.BadRequest($"Currency '{normalized}' is not configured on the Maxio site.");
        }

        var pricePoint = await ReadDefaultPricePointAsync(plan.ProductId, cancellationToken);
        if (pricePoint.Type == PricePointType.Custom)
        {
            throw MaxioBillingException.BadRequest("A custom price point cannot be given currency prices.");
        }

        if (pricePoint.Id is null)
        {
            throw new MaxioBillingException(502, "Maxio returned a price point without an id.");
        }

        var pricePointId = pricePoint.Id.Value;
        var cents = (int)Math.Round(price * 100m, MidpointRounding.AwayFromZero);
        var roles = new List<CurrencyPriceRole> { CurrencyPriceRole.Baseline };
        if (pricePoint.TrialPriceInCents is not null)
        {
            roles.Add(CurrencyPriceRole.Trial);
        }

        if (pricePoint.InitialChargeInCents is not null)
        {
            roles.Add(CurrencyPriceRole.Initial);
        }

        return await _converge.Once(
            $"currencyprice:{pricePointId}:{normalized}",
            find: async token =>
            {
                var current = await ReadPricePointAsync(plan.ProductId, pricePointId, token);
                return current.CurrencyPrices?
                    .FirstOrDefault(cp => string.Equals(cp.Currency, normalized, StringComparison.OrdinalIgnoreCase));
            },
            write: async token =>
            {
                try
                {
                    var response = await _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = roles
                                    .Select(role => new CreateProductCurrencyPrice
                                    {
                                        Currency = normalized,
                                        Price = cents,
                                        Role = role
                                    })
                                    .ToList()
                            }
                        },
                        cancellationToken: token);

                    return response.CurrencyPrices
                        .FirstOrDefault(cp => string.Equals(cp.Currency, normalized, StringComparison.OrdinalIgnoreCase))
                        ?? throw new MaxioBillingException(502, "Maxio returned no currency price.");
                }
                catch (ApiException<CreateProductCurrencyPricesError> ex)
                {
                    var detail = ex.Error.TryGetErrorArrayMapResponse1(out var body) ? Describe(body) : null;
                    throw Translate(ex, "Could not add the currency price.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
    }

    public async Task<UsageSummary> GetUsageAsync(
        int subscriptionId,
        DateOnly date,
        CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        cancellationToken = budget.Token;
        var components = await ListSubscriptionComponentsAsync(subscriptionId, cancellationToken);
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);
        var lines = new List<UsageLine>();
        var truncated = false;

        foreach (var component in components)
        {
            if (component.Kind != ComponentKind.MeteredComponent
                || component.ArchivedAt is not null
                || component.ComponentId is null)
            {
                continue;
            }

            var usages = await ListUsagesAsync(subscriptionId, component.ComponentId.Value, start, end, cancellationToken);
            truncated |= usages.Truncated;

            var total = usages.Items
                .Where(u => u.CreatedAt is not null && u.CreatedAt.Value.Date == start.Date)
                .Sum(u => Quantity(u.Quantity));

            lines.Add(new UsageLine(component.ComponentId, component.ComponentHandle, component.Name, total));
        }

        return new UsageSummary(date, lines.Sum(l => l.Quantity), lines, truncated);
    }

    private async Task<PagedResult<ProductResponse>> ListAllProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<ProductResponse>();
        var page = 1;

        while (true)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.Products.ListProducts(
                    new ListProductsRequest { Page = page, PerPage = PageSize, IncludeArchived = false },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex, "Could not list the plans.");
            }
            catch (SdkException ex)
            {
                throw TranslateTransport(ex);
            }

            products.AddRange(items);
            if (items.Count < PageSize)
            {
                return new PagedResult<ProductResponse>(products, false);
            }

            page++;
            if (page > MaxPages)
            {
                _logger.LogWarning("Maxio product listing stopped at the page cap ({MaxPages}); the plan list is partial.", MaxPages);
                return new PagedResult<ProductResponse>(products, true);
            }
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
            throw Translate(ex, $"Could not read customer '{reference}'.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var (firstName, lastName, email) = SplitIdentity(reference);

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
                            Reference = reference
                        }
                    }
                },
                cancellationToken: cancellationToken);

            return response.Customer;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.TryGetCustomerErrorResponse1(out var body) ? Describe(body) : null;
            throw Translate(ex, "Could not create the customer.", detail);
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetRawError(out var raw) ? TryReadRaw(raw) : null;
            throw Translate(ex, "Could not look up the subscription.", detail);
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);

            return response.Subscription
                   ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, $"Could not read subscription {subscriptionId}.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return response
                .Select(item => item.Subscription)
                .Where(subscription => subscription is not null)
                .Select(subscription => subscription!)
                .ToList();
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "Could not list the customer's subscriptions.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<IReadOnlyList<SubscriptionComponent>> ListSubscriptionComponentsAsync(
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken);

            return response
                .Select(item => item.Component)
                .Where(component => component is not null)
                .Select(component => component!)
                .ToList();
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "Could not list the subscription's components.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<PagedResult<Usage>> ListUsagesAsync(
        int subscriptionId,
        int componentId,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken)
    {
        var usages = new List<Usage>();
        var page = 1;

        while (true)
        {
            IReadOnlyList<UsageResponse> items;
            try
            {
                items = await _client.SubscriptionComponents.ListUsages(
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
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex, "Could not read the subscription's usage.");
            }
            catch (SdkException ex)
            {
                throw TranslateTransport(ex);
            }

            usages.AddRange(items.Select(item => item.Usage));
            if (items.Count < PageSize)
            {
                return new PagedResult<Usage>(usages, false);
            }

            page++;
            if (page > MaxPages)
            {
                _logger.LogWarning("Maxio usage listing stopped at the page cap ({MaxPages}); the usage is partial.", MaxPages);
                return new PagedResult<Usage>(usages, true);
            }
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
                .Select(item => item.ProductFamily)
                .Where(family => family is not null)
                .Select(family => family!)
                .ToList();
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, "Could not list the product families.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<ProductFamily> GetOrCreateFamilyAsync(CatalogBrand brand, CancellationToken cancellationToken)
    {
        var handle = Slug(brand.Brand);

        return await _converge.Once(
            $"family:{handle}",
            find: async token =>
            {
                var families = await ListProductFamiliesAsync(token);
                return families.FirstOrDefault(family =>
                    string.Equals(family.Handle, handle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(family.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
            },
            write: async token =>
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
                                    Handle = handle
                                }
                            }
                        },
                        cancellationToken: token);

                    return response.ProductFamily
                           ?? throw new MaxioBillingException(502, "Maxio returned no product family.");
                }
                catch (ApiException<CreateProductFamilyError> ex)
                {
                    var detail = ex.Error.TryGetErrorListResponse1(out var body) ? Join(body) : null;
                    throw Translate(ex, "Could not create the brand's product family.", detail);
                }
                catch (SdkException ex)
                {
                    throw TranslateTransport(ex);
                }
            },
            cancellationToken);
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
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, $"Could not read product '{handle}'.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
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
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, $"Could not read product {productId}.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<ProductPricePoint> ReadDefaultPricePointAsync(
        int productId,
        CancellationToken cancellationToken)
    {
        var product = await ReadProductAsync(productId, cancellationToken);
        var pricePointId = product.DefaultProductPricePointId
                           ?? throw MaxioBillingException.BadRequest($"Plan {productId} has no default price point.");
        return await ReadPricePointAsync(productId, pricePointId, cancellationToken);
    }

    private async Task<ProductPricePoint> ReadPricePointAsync(
        int productId,
        int pricePointId,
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

            return response.PricePoint;
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, $"Could not read price point {pricePointId}.");
        }
        catch (SdkException ex)
        {
            throw TranslateTransport(ex);
        }
    }

    private async Task<CollectionMethod> GetCardlessCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;
    }

    private static CancellationTokenSource Budget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        return budget;
    }

    private static bool IsLive(SubscriptionState? state) =>
        state == SubscriptionState.Active || state == SubscriptionState.Trialing;

    private static bool SameDay(DateTimeOffset? actual, DateTimeOffset expected) =>
        actual is not null && actual.Value.Date == expected.Date;

    private static decimal Quantity(Quantity1? quantity)
    {
        if (quantity is null)
        {
            return 0m;
        }

        if (quantity.TryGetInt(out var whole))
        {
            return whole;
        }

        if (quantity.TryGetString(out var text)
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0m;
    }

    private static bool FamilyMatchesBrand(ProductFamily? family, CatalogBrand brand)
    {
        if (family is null || string.IsNullOrWhiteSpace(brand.Brand))
        {
            return false;
        }

        return (!string.IsNullOrWhiteSpace(family.Handle)
                && string.Equals(family.Handle, Slug(brand.Brand), StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrWhiteSpace(family.Name)
                   && string.Equals(family.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
    }

    private static string Slug(string value)
    {
        var builder = new List<char>(value.Length);
        var pendingDash = false;

        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Add(character);
                pendingDash = false;
            }
            else if (!pendingDash && builder.Count > 0)
            {
                builder.Add('-');
                pendingDash = true;
            }
        }

        while (builder.Count > 0 && builder[^1] == '-')
        {
            builder.RemoveAt(builder.Count - 1);
        }

        return builder.Count == 0 ? "plan" : new string(builder.ToArray());
    }

    private static (string FirstName, string LastName, string Email) SplitIdentity(string userName)
    {
        var email = userName.Contains('@', StringComparison.Ordinal) ? userName : $"{userName}@eshop.local";
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Shopper";
        var last = parts.Length > 1 ? parts[^1] : "Shopper";

        return (Capitalize(first), Capitalize(last), email);
    }

    private static string Capitalize(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? "Shopper"
            : char.ToUpperInvariant(value[0]) + value[1..];

    private static string? Join(ErrorListResponse1? body) =>
        body is null || body.Errors.Count == 0 ? null : string.Join("; ", body.Errors);

    private static string? Describe(CustomerErrorResponse1? body)
    {
        if (body?.Errors is null)
        {
            return null;
        }

        string? detail = null;
        if (body.Errors.TryGetCustomerError(out var customerError))
        {
            detail = customerError.Customer;
        }
        else if (body.Errors.TryGetListOfString(out var errors))
        {
            detail = errors.Count == 0 ? null : string.Join("; ", errors);
        }

        return string.IsNullOrWhiteSpace(detail) ? null : detail;
    }

    private static string? Describe(ErrorArrayMapResponse1? body)
    {
        if (body?.Errors is null || body.Errors.Count == 0)
        {
            return null;
        }

        return string.Join("; ", body.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));
    }

    private static string? Describe(CancelSubscriptionErrorResponse? body)
    {
        if (body is null)
        {
            return null;
        }

        if (body.TryGetErrorListResponse1(out var list))
        {
            return Join(list);
        }

        if (body.TryGetSingleErrorResponse1(out var single))
        {
            return string.IsNullOrWhiteSpace(single.Error) ? null : single.Error;
        }

        return null;
    }

    private static string? TryReadRaw(RawError? raw)
    {
        if (raw is null)
        {
            return null;
        }

        try
        {
            var text = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadRaw(ApiError? error)
    {
        if (error is null)
        {
            return null;
        }

        return error.TryGetRawError(out var raw) ? TryReadRaw(raw) : null;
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

        return code is >= 400 and < 500 ? code : 502;
    }

    private static MaxioBillingException Translate(ApiException<RawError> exception, string fallback)
    {
        var reason = TryReadRaw(exception.Error)
                     ?? $"{fallback} Maxio returned {(int)exception.StatusCode} ({exception.StatusCode}).";
        return new MaxioBillingException(MapStatus(exception.StatusCode), reason, exception);
    }

    private static MaxioBillingException Translate<TError>(
        ApiException<TError> exception,
        string fallback,
        string? detail) where TError : ApiError
    {
        var reason = detail
                     ?? TryReadRaw(exception.Error)
                     ?? $"{fallback} Maxio returned {(int)exception.StatusCode} ({exception.StatusCode}).";
        return new MaxioBillingException(MapStatus(exception.StatusCode), reason, exception);
    }

    private static MaxioBillingException TranslateTransport(SdkException exception)
    {
        var status = exception is SdkTimeoutException ? 504 : 502;
        return new MaxioBillingException(status, "Maxio could not be reached.", exception);
    }
}
