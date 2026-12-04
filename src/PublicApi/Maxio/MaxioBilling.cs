using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every public method runs under one total time budget.
/// </summary>
public class MaxioBilling
{
    private const int PerPage = 200;
    private const int MaxPages = 200;

    private readonly MaxioGateway _gw;
    private readonly MaxioClaimStore _claims;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioGateway gateway, MaxioClaimStore claims, ILogger<MaxioBilling> logger)
    {
        _gw = gateway;
        _claims = claims;
        _logger = logger;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient Client => _gw.Client;

    // ------------------------------------------------------------------ plans (features 1, 8, 9)

    /// <summary>Feature 1.</summary>
    public Task<ListPlansResponse> ListPlansAsync(CancellationToken requestAborted) =>
        _gw.BoundedAsync(requestAborted, async ct =>
        {
            var (products, truncated) = await OfferedProductsAsync(ct);
            return new ListPlansResponse { Plans = products.Select(ToPlan).ToList(), Truncated = truncated };
        });

    /// <summary>The plans shoppers may subscribe to: every non-archived Maxio product (a plan is a product).</summary>
    private async Task<(List<Product> Products, bool Truncated)> OfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (int page = 1; page <= MaxPages; page++)
        {
            var batch = await _gw.CallAsync((o, token) => Client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, o, token), ct);
            foreach (var item in batch)
            {
                if (item.Product != null && item.Product.ArchivedAt == null && !string.IsNullOrEmpty(item.Product.Handle))
                {
                    all.Add(item.Product);
                }
            }
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = p.ProductFamily?.Name,
    };

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "planHandle is required.");
        }
        var (products, _) = await OfferedProductsAsync(ct);
        var product = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (product == null)
        {
            throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
        }
        return product;
    }

    /// <summary>Feature 8.</summary>
    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, IReadRepository<CatalogBrand> brands, CancellationToken requestAborted) =>
        _gw.BoundedAsync(requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
            if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");
            if (request.MonthlyPrice < 0 || decimal.Round(request.MonthlyPrice, 2) != request.MonthlyPrice)
            {
                throw new BillingException(400, "monthlyPrice must be zero or more with at most two decimals.");
            }
            var handle = Slug(request.Name);
            if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
            long cents = decimal.ToInt64(request.MonthlyPrice * 100m);

            var catalogBrands = await brands.ListAsync(ct);
            var brand = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (brand == null)
            {
                throw new BillingException(422, $"'{request.Brand}' is not a brand in the shop's catalog.");
            }

            string familyHandle = $"eshop-brand-{brand.Id}";
            await EnsureBrandFamilyAsync(brand, familyHandle, ct);

            return await _claims.RunOnceAsync($"plan:{brand.Id}:{handle}",
                async token =>
                {
                    var existing = await FindProductByHandleAsync(handle, token);
                    if (existing != null) return (SamePlanOrConflict(existing, request, familyHandle, cents), existing.Id?.ToString(CultureInfo.InvariantCulture));

                    try
                    {
                        var created = await _gw.CallAsync((o, t) => Client.Products.CreateProduct(new CreateProductRequest
                        {
                            ProductFamilyId = $"handle:{familyHandle}",
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = request.Name.Trim(),
                                    Description = request.Name.Trim(),
                                    PriceInCents = cents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                    Handle = handle,
                                    RequireCreditCard = false,
                                }
                            }
                        }, o, t), token, write: true,
                        reconcile: async t => (await FindProductByHandleAsync(handle, t)) is { } p ? new ProductResponse { Product = p } : null);
                        return (ToPlan(created.Product), created.Product.Id?.ToString(CultureInfo.InvariantCulture));
                    }
                    catch (BillingException ex) when (ex.MaxioStatus == 422)
                    {
                        // a racing create (or another system) made it first: what the caller wanted exists now
                        var winner = await FindProductByHandleAsync(handle, token);
                        if (winner == null) throw;
                        return (SamePlanOrConflict(winner, request, familyHandle, cents), winner.Id?.ToString(CultureInfo.InvariantCulture));
                    }
                },
                async (_, token) =>
                {
                    var p = await FindProductByHandleAsync(handle, token)
                        ?? throw new BillingException(409, "The plan is in an inconsistent state; try again.");
                    return SamePlanOrConflict(p, request, familyHandle, cents);
                }, ct);
        });

    private static PlanDto SamePlanOrConflict(Product existing, CreatePlanRequest request, string familyHandle, long cents)
    {
        if (existing.ArchivedAt != null || existing.ProductFamily?.Handle != familyHandle || existing.PriceInCents != cents)
        {
            throw new BillingException(409, $"A different plan with handle '{existing.Handle}' already exists.");
        }
        return ToPlan(existing);
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var r = await _gw.CallAsync((o, t) => Client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, o, t), ct);
            return r.Product;
        }
        catch (BillingException ex) when (ex.MaxioStatus == 404)
        {
            return null;
        }
    }

    private async Task EnsureBrandFamilyAsync(CatalogBrand brand, string familyHandle, CancellationToken ct)
    {
        await _claims.RunOnceAsync($"family:{brand.Id}",
            async token =>
            {
                if (await FindFamilyAsync(familyHandle, token) != null) return (true, null);
                try
                {
                    await _gw.CallAsync((o, t) => Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle, Description = $"Plans of the {brand.Brand} brand" }
                        }
                    }, o, t), token, write: true,
                    reconcile: async t => (await FindFamilyAsync(familyHandle, t)) is { } f ? new ProductFamilyResponse { ProductFamily = f } : null);
                }
                catch (BillingException ex) when (ex.MaxioStatus == 422)
                {
                    // handle taken: a concurrent create won; use the family that exists
                    if (await FindFamilyAsync(familyHandle, token) == null) throw;
                }
                return (true, null);
            },
            async (_, token) =>
            {
                if (await FindFamilyAsync(familyHandle, token) == null) throw new BillingException(409, "The brand is not ready yet; try again.");
                return true;
            }, ct);
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var list = await _gw.CallAsync((o, t) => Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), o, t), ct);
        return list.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == handle && f.ArchivedAt == null);
    }

    /// <summary>Feature 9.</summary>
    public Task<PlanCurrencyPricesDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken requestAborted) =>
        _gw.BoundedAsync(requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.Currency) || request.Currency.Trim().Length != 3)
            {
                throw new BillingException(400, "currency must be a three-letter currency code.");
            }
            if (request.Price <= 0 || decimal.Round(request.Price, 2) != request.Price)
            {
                throw new BillingException(400, "price must be above zero with at most two decimals.");
            }
            var currency = request.Currency.Trim().ToUpperInvariant();

            var product = (await _gw.CallAsync((o, t) => Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, o, t), ct)).Product;
            if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");

            var site = (await _gw.CallAsync((o, t) => Client.Sites.ReadSite(o, t), ct)).Site;
            var allowed = site?.NonPrimaryCurrencies ?? new List<string>();
            if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            {
                throw new BillingException(422, $"'{currency}' cannot be used: the billing site accepts prices in {(allowed.Count == 0 ? "no other currency" : string.Join(", ", allowed))} besides its main currency {site?.Currency}.");
            }

            int pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(409, "The plan has no default price point.");

            async Task<ProductPricePointResponse> ReadPointAsync(CancellationToken t) =>
                await _gw.CallAsync((o, tk) => Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true,
                }, o, tk), t);

            var point = (await ReadPointAsync(ct)).PricePoint;
            if (point.Type == PricePointType.Custom)
            {
                throw new BillingException(409, "The plan's price point is a custom one; currency prices cannot be set on it.");
            }
            if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            {
                throw new BillingException(409, "The plan has trial or setup pricing; a currency price cannot be set for it through this endpoint.");
            }

            return await _claims.WithLockAsync($"currency:{planId}:{currency}", async token =>
            {
                var current = (await ReadPointAsync(token)).PricePoint;
                var existing = current.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
                try
                {
                    if (existing?.Id is int existingId)
                    {
                        await _gw.CallAsync((o, t) => Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existingId, Price = (double)request.Price } }
                            }
                        }, o, t), token, write: true);
                    }
                    else
                    {
                        await _gw.CallAsync((o, t) => Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = currency, Price = CurrencyWireValue(request.Price), Role = CurrencyPriceRole.Baseline }
                                }
                            }
                        }, o, t), token, write: true);

                        if (request.Price != decimal.Truncate(request.Price))
                        {
                            // create takes whole numbers; the cents are set by the update, which takes decimals
                            var made = (await ReadPointAsync(token)).PricePoint.CurrencyPrices?
                                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
                            if (made?.Id is int madeId)
                            {
                                await _gw.CallAsync((o, t) => Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                                {
                                    ProductPricePointId = pricePointId,
                                    Body = new UpdateCurrencyPricesRequest
                                    {
                                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = madeId, Price = (double)request.Price } }
                                    }
                                }, o, t), token, write: true);
                            }
                        }
                    }
                }
                catch (BillingException ex) when (ex.MaxioStatus == 422 || ex.StatusCode == 502)
                {
                    // refused as "already defined", or the outcome is unknown: the re-read decides
                    var after = (await ReadPointAsync(token)).PricePoint;
                    if (!HasPrice(after, currency, request.Price)) throw;
                }

                var final = (await ReadPointAsync(token)).PricePoint;
                return new PlanCurrencyPricesDto
                {
                    PlanId = planId,
                    Handle = product.Handle ?? string.Empty,
                    CurrencyPrices = (final.CurrencyPrices ?? new List<CurrencyPrice>()).Select(c => new CurrencyPriceDto
                    {
                        Id = c.Id,
                        Currency = c.Currency,
                        Price = c.Price,
                        Role = c.Role?.Value,
                    }).ToList(),
                };
            }, ct);
        });

    private static bool HasPrice(ProductPricePoint point, string currency, decimal price) =>
        point.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)
            && c.Price.HasValue && (decimal)c.Price.Value == price) == true;

    // The create operation takes a whole number; see MaxioBillingNotes in the plan for the unit decision.
    private static int CurrencyWireValue(decimal price) => decimal.ToInt32(decimal.Truncate(price));

    // ------------------------------------------------------------------ subscriptions (features 2-7, 10)

    private static bool Is(SubscriptionState? state, SubscriptionState other) => state != null && state == other;

    private static bool IsPaused(SubscriptionState? s) => Is(s, SubscriptionState.OnHold) || Is(s, SubscriptionState.Paused);
    private static bool IsLive(SubscriptionState? s) => Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing);

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct) =>
        (await _gw.CallAsync((o, t) => Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, o, t), ct)).Subscription;

    /// <summary>The subscription, only when it belongs to the caller (otherwise 404, so ids are not disclosed).</summary>
    private async Task<Subscription> OwnedSubscriptionAsync(int id, string userName, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(id, ct);
        }
        catch (BillingException ex) when (ex.MaxioStatus == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct, string? message = null)
    {
        var dto = new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.Value,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            BalanceInCents = sub.BalanceInCents ?? 0,
            NextBillingAt = sub.NextAssessmentAt,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = sub.CancelAtEndOfPeriod ?? false,
            AutomaticallyResumeAt = sub.AutomaticallyResumeAt,
            Message = message,
        };
        bool owes = dto.BalanceInCents != 0
            || Is(sub.State, SubscriptionState.PastDue) || Is(sub.State, SubscriptionState.Unpaid) || Is(sub.State, SubscriptionState.SoftFailure);
        if (!owes)
        {
            var (open, complete) = await HasOpenInvoiceAsync(dto.Id, ct);
            owes = open || !complete;
            dto.PaidCheckComplete = complete;
        }
        dto.Paid = !owes;
        return dto;
    }

    private async Task<(bool Open, bool Complete)> HasOpenInvoiceAsync(int subscriptionId, CancellationToken ct)
    {
        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Pending, InvoiceStatus.Processing })
        {
            for (int page = 1; ; page++)
            {
                if (page > MaxPages) return (false, false);
                var r = await _gw.CallAsync((o, t) => Client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = subscriptionId,
                    Status = status,
                    Page = page,
                    PerPage = PerPage,
                }, o, t), ct);
                if (r.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0))
                {
                    return (true, true);
                }
                if (r.Invoices.Count < PerPage) break;
            }
        }
        return (false, true);
    }

    /// <summary>Feature 3.</summary>
    public Task<SubscriptionDto> GetSubscriptionAsync(int id, string userName, CancellationToken requestAborted) =>
        _gw.BoundedAsync(requestAborted, async ct => await ToDtoAsync(await OwnedSubscriptionAsync(id, userName, ct), ct));

    private async Task<Customer> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var found = await FindCustomerAsync(userName, ct);
        if (found != null) return found;

        return await _claims.RunOnceAsync($"customer:{userName.ToLowerInvariant()}",
            async token =>
            {
                var again = await FindCustomerAsync(userName, token);
                if (again != null) return (again, again.Id?.ToString(CultureInfo.InvariantCulture));
                var (first, last) = SplitName(userName);
                try
                {
                    var created = await _gw.CallAsync((o, t) => Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = last, Email = userName, Reference = userName }
                        }
                    }, o, t), token, write: true,
                    reconcile: async t => (await FindCustomerAsync(userName, t)) is { } c ? new CustomerResponse { Customer = c } : null);
                    return (created.Customer, created.Customer.Id?.ToString(CultureInfo.InvariantCulture));
                }
                catch (BillingException ex) when (ex.MaxioStatus == 422)
                {
                    var winner = await FindCustomerAsync(userName, token);
                    if (winner == null) throw;
                    return (winner, winner.Id?.ToString(CultureInfo.InvariantCulture));
                }
            },
            async (_, token) => await FindCustomerAsync(userName, token)
                ?? throw new BillingException(409, "Your billing profile is still being prepared; try again."),
            ct);
    }

    private async Task<Customer?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            var r = await _gw.CallAsync((o, t) => Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, o, t), ct);
            return r.Customer;
        }
        catch (BillingException ex) when (ex.MaxioStatus == 404)
        {
            return null;
        }
    }

    private static (string First, string Last) SplitName(string userName)
    {
        var local = userName.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s.Substring(1);
        if (parts.Length == 0) return ("Shopper", "User");
        if (parts.Length == 1) return (Cap(parts[0]), "User");
        return (Cap(parts[0]), Cap(parts[^1]));
    }

    private CollectionMethod? _collectionMethod;

    private async Task<CollectionMethod> NoCardCollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod != null) return _collectionMethod;
        var site = (await _gw.CallAsync((o, t) => Client.Sites.ReadSite(o, t), ct)).Site;
        _collectionMethod = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        return _collectionMethod;
    }

    /// <summary>Feature 2. Returns the subscription and whether it was created by this call.</summary>
    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(SubscribeRequest request, string userName, CancellationToken requestAborted) =>
        _gw.BoundedAsync(requestAborted, async ct =>
        {
            var plan = await RequireOfferedPlanAsync(request.PlanHandle, ct);
            var customer = await EnsureCustomerAsync(userName, ct);
            int customerId = customer.Id ?? throw new BillingException(502, "The billing profile has no id.");
            bool created = false;

            var sub = await _claims.RunOnceAsync($"subscribe:{userName.ToLowerInvariant()}:{plan.Handle}",
                async token =>
                {
                    var existing = await FindCustomerSubscriptionAsync(customerId, plan.Handle!, token);
                    if (existing != null) return (existing, existing.Id?.ToString(CultureInfo.InvariantCulture));

                    var method = await NoCardCollectionMethodAsync(token);
                    var response = await _gw.CallAsync((o, t) => Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                            }
                        }
                    }, o, t), token, write: true,
                    reconcile: async t => (await FindCustomerSubscriptionAsync(customerId, plan.Handle!, t)) is { } s ? new SubscriptionResponse { Subscription = s } : null);
                    created = true;
                    return (response.Subscription, response.Subscription.Id?.ToString(CultureInfo.InvariantCulture));
                },
                async (id, token) =>
                {
                    if (int.TryParse(id, out var subId))
                    {
                        var s = await ReadSubscriptionAsync(subId, token);
                        return s;
                    }
                    return await FindCustomerSubscriptionAsync(customerId, plan.Handle!, token)
                        ?? throw new BillingException(409, "The subscription is still being created; try again.");
                }, ct);

            if (!created && (Is(sub.State, SubscriptionState.Canceled) || Is(sub.State, SubscriptionState.Expired)))
            {
                throw new BillingException(409, "You already had a subscription to this plan, and it is cancelled; restart it instead of subscribing again.");
            }
            return (await ToDtoAsync(sub, ct, created ? null : "You already hold this subscription."), created);
        });

    private async Task<Subscription?> FindCustomerSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var list = await _gw.CallAsync((o, t) => Client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, o, t), ct);
        var mine = list.Select(r => r.Subscription).Where(s => s != null && s.Product?.Handle == planHandle).ToList();
        return mine.FirstOrDefault(s => !Is(s.State, SubscriptionState.Canceled) && !Is(s.State, SubscriptionState.Expired))
            ?? mine.OrderByDescending(s => s.Id).FirstOrDefault();
    }

    // -- state transitions: serialised per subscription, every one reads the state first and reports where the caller ended up

    private Task<SubscriptionDto> TransitionAsync(int id, string? userName, CancellationToken requestAborted,
        Func<Subscription, CancellationToken, Task<(Subscription Result, string? Message)>> body) =>
        _gw.BoundedAsync(requestAborted, async ct =>
        {
            return await _claims.WithLockAsync($"txn:{id}", async token =>
            {
                var sub = userName != null ? await OwnedSubscriptionAsync(id, userName, token) : await ReadAdminSubscriptionAsync(id, token);
                var (result, message) = await body(sub, token);
                return await ToDtoAsync(result, token, message);
            }, ct);
        });

    private async Task<Subscription> ReadAdminSubscriptionAsync(int id, CancellationToken ct)
    {
        try { return await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.MaxioStatus == 404) { throw new BillingException(404, "Subscription not found."); }
    }

    private static BillingException NotAllowed(Subscription sub, string what) =>
        new(409, $"A subscription in state '{sub.State?.Value}' cannot be {what}.");

    private Task<Subscription> DoPauseAsync(Subscription sub, CancellationToken ct) =>
        Verified(sub, ct, s => IsPaused(s.State), async (o, t) => (await Client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = sub.Id!.Value }, o, t)).Subscription, write: true);

    private Task<Subscription> DoResumeAsync(Subscription sub, CancellationToken ct) =>
        Verified(sub, ct, s => IsLive(s.State), async (o, t) => (await Client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = sub.Id!.Value }, o, t)).Subscription, write: false);

    private Task<Subscription> DoCancelAsync(Subscription sub, CancellationToken ct) =>
        Verified(sub, ct, s => Is(s.State, SubscriptionState.Canceled), async (o, t) => (await Client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = sub.Id!.Value }, o, t)).Subscription, write: true);

    /// <summary>Brings a canceled (or trial-ended / unpaid) subscription back; what the shopper owed stays owed.</summary>
    private Task<Subscription> DoReactivateAsync(Subscription sub, CancellationToken ct) =>
        Verified(sub, ct, s => IsLive(s.State), async (o, t) => (await Client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = sub.Id!.Value,
                Body = new ReactivateSubscriptionRequest
                {
                    PreserveBalance = true,
                    Resume = Resume.ResumeOptions(new ResumeOptions { RequireResume = false }),
                }
            }, o, t)).Subscription, write: true);

    private async Task<Subscription> Verified(Subscription before, CancellationToken ct, Func<Subscription, bool> landed,
        Func<MaxioAdvancedBilling.Core.RequestOptions, CancellationToken, Task<Subscription>> act, bool write)
    {
        int id = before.Id!.Value;
        return await _gw.CallAsync<Subscription>((o, t) => act(o, t), ct, write: write,
            reconcile: async t =>
            {
                var after = await ReadSubscriptionAsync(id, t);
                return landed(after) ? after : null;
            });
    }

    /// <summary>Feature 4.</summary>
    public Task<SubscriptionDto> PauseAsync(int id, string userName, CancellationToken ct) =>
        TransitionAsync(id, userName, ct, async (sub, token) =>
        {
            if (IsPaused(sub.State)) return (sub, "The subscription was already paused.");
            if (!IsLive(sub.State)) throw NotAllowed(sub, "paused (only active or trialing subscriptions can be)");
            return (await DoPauseAsync(sub, token), null);
        });

    public Task<SubscriptionDto> ResumeAsync(int id, string userName, CancellationToken ct) =>
        TransitionAsync(id, userName, ct, async (sub, token) =>
        {
            if (IsLive(sub.State)) return (sub, "The subscription was already active.");
            if (Is(sub.State, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is cancelled; restart it instead of resuming it.");
            if (!IsPaused(sub.State)) throw NotAllowed(sub, "resumed (only paused subscriptions can be)");
            return (await DoResumeAsync(sub, token), "Resumed. If the renewal date had passed, the renewal was charged now.");
        });

    /// <summary>Feature 5.</summary>
    public Task<SubscriptionDto> CancelAsync(int id, string userName, CancellationToken ct) =>
        TransitionAsync(id, userName, ct, async (sub, token) =>
        {
            if (Is(sub.State, SubscriptionState.Canceled)) return (sub, "The subscription was already cancelled.");
            if (Is(sub.State, SubscriptionState.Expired) || Is(sub.State, SubscriptionState.AwaitingSignup) || Is(sub.State, SubscriptionState.Pending)
                || Is(sub.State, SubscriptionState.Assessing) || Is(sub.State, SubscriptionState.FailedToCreate))
            {
                throw NotAllowed(sub, "cancelled");
            }
            return (await DoCancelAsync(sub, token), null);
        });

    public Task<SubscriptionDto> RestartAsync(int id, string userName, CancellationToken ct) =>
        TransitionAsync(id, userName, ct, async (sub, token) =>
        {
            if (IsLive(sub.State))
            {
                if (sub.CancelAtEndOfPeriod == true || sub.DelayedCancelAt != null)
                {
                    await _gw.CallAsync((o, t) => Client.SubscriptionStatus.CancelDelayedCancellation(
                        new CancelDelayedCancellationRequest { SubscriptionId = id }, o, t), token, write: true);
                    return (await ReadSubscriptionAsync(id, token), "The scheduled cancellation was removed.");
                }
                return (sub, "The subscription was not cancelled.");
            }
            if (IsPaused(sub.State)) return (await DoResumeAsync(sub, token), "The subscription was paused, so it was resumed.");
            if (Is(sub.State, SubscriptionState.Canceled) || Is(sub.State, SubscriptionState.Unpaid) || Is(sub.State, SubscriptionState.TrialEnded))
            {
                return (await DoReactivateAsync(sub, token), "Restarted. Anything owed before the cancellation is still owed.");
            }
            throw NotAllowed(sub, "restarted");
        });

    /// <summary>Feature 6: whatever state it is in, ends on the new plan.</summary>
    public Task<SubscriptionDto> SwitchPlanAsync(int id, SwitchPlanRequest request, string userName, CancellationToken ct) =>
        TransitionAsync(id, userName, ct, async (sub, token) =>
        {
            var plan = await RequireOfferedPlanAsync(request.PlanHandle, token);
            if (sub.Product?.Handle == plan.Handle && !Is(sub.State, SubscriptionState.Canceled))
            {
                return (sub, "The subscription is already on this plan.");
            }

            if (Is(sub.State, SubscriptionState.Expired) || Is(sub.State, SubscriptionState.AwaitingSignup) || Is(sub.State, SubscriptionState.Pending)
                || Is(sub.State, SubscriptionState.Assessing) || Is(sub.State, SubscriptionState.FailedToCreate))
            {
                throw NotAllowed(sub, "switched to another plan");
            }

            if (IsPaused(sub.State)) sub = await DoResumeAsync(sub, token);
            else if (Is(sub.State, SubscriptionState.Canceled) || Is(sub.State, SubscriptionState.Unpaid) || Is(sub.State, SubscriptionState.TrialEnded))
            {
                sub = await DoReactivateAsync(sub, token);
            }

            if (sub.Product?.Handle == plan.Handle) return (sub, "Switched to the new plan.");

            Subscription result;
            if (IsLive(sub.State))
            {
                result = (await _gw.CallAsync((o, t) => Client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false }
                        }
                    }, o, t), token, write: true,
                    reconcile: async t => (await ReadSubscriptionAsync(id, t)) is { } s && s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null)).Subscription;
            }
            else
            {
                // past_due / soft_failure / suspended: the migration endpoint does not take them; a plain update does
                result = (await _gw.CallAsync((o, t) => Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, o, t), token, write: true,
                reconcile: async t => (await ReadSubscriptionAsync(id, t)) is { } s && s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null)).Subscription;
            }

            var after = await ReadSubscriptionAsync(id, token);
            if (after.Product?.Handle != plan.Handle)
            {
                throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
            }
            return (after, "Switched to the new plan; a new billing period starts now.");
        });

    /// <summary>Feature 10 (staff): the subscriber is billed on that date, whatever state the subscription was in.</summary>
    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, NextBillingDateRequest request, CancellationToken ct)
    {
        if (request.Date == null) throw new BillingException(400, "date is required (yyyy-MM-dd).");
        var date = request.Date.Value;
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(422, "The next billing date must be after today.");

        return TransitionAsync(id, null, ct, async (sub, token) =>
        {
            if (Is(sub.State, SubscriptionState.Expired) || Is(sub.State, SubscriptionState.AwaitingSignup) || Is(sub.State, SubscriptionState.Pending)
                || Is(sub.State, SubscriptionState.Assessing) || Is(sub.State, SubscriptionState.FailedToCreate) || Is(sub.State, SubscriptionState.Suspended))
            {
                throw NotAllowed(sub, "given a next billing date");
            }
            if (IsPaused(sub.State)) sub = await DoResumeAsync(sub, token);
            else if (Is(sub.State, SubscriptionState.Canceled) || Is(sub.State, SubscriptionState.Unpaid) || Is(sub.State, SubscriptionState.TrialEnded))
            {
                sub = await DoReactivateAsync(sub, token);
            }

            // noon UTC lands on the same calendar date for sites between UTC-12 and UTC+11
            var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, TimeSpan.Zero);
            await _gw.CallAsync((o, t) => Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, o, t), token, write: true,
            reconcile: async t => (await ReadSubscriptionAsync(id, t)) is { } s && BillsOn(s, date) ? new SubscriptionResponse { Subscription = s } : null);

            var after = await ReadSubscriptionAsync(id, token);
            if (!BillsOn(after, date))
            {
                throw new BillingException(502, $"The billing system did not apply the date (next billing {after.NextAssessmentAt:O}, period ends {after.CurrentPeriodEndsAt:O}).");
            }
            return (after, $"The subscriber will be billed on {date:yyyy-MM-dd}.");
        });
    }

    private static bool BillsOn(Subscription s, DateOnly date) =>
        (s.NextAssessmentAt is { } n && (DateOnly.FromDateTime(n.Date) == date || DateOnly.FromDateTime(n.UtcDateTime) == date))
        || (s.CurrentPeriodEndsAt is { } e && (DateOnly.FromDateTime(e.Date) == date || DateOnly.FromDateTime(e.UtcDateTime) == date));

    /// <summary>Feature 7.</summary>
    public Task<UsageDto> GetUsageAsync(int id, string? date, string userName, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must look like 2026-12-31.");
        }
        return _gw.BoundedAsync(requestAborted, async ct =>
        {
            await OwnedSubscriptionAsync(id, userName, ct);
            var components = await _gw.CallAsync((o, t) => Client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, o, t), ct);

            var dto = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            // Ask for a day either side and keep the usages recorded on the picked calendar day (as the site stamps it):
            // Maxio's bounds are inclusive and time-zone-blind, so the exact day is decided here.
            var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero).AddDays(-1);
            foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null))
            {
                if (c!.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) continue;
                var row = new UsageComponentDto { ComponentId = c.ComponentId!.Value, Name = c.Name, Unit = c.UnitName };
                for (int page = 1; page <= MaxPages; page++)
                {
                    var batch = await _gw.CallAsync((o, t) => Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c.ComponentId.Value),
                        SinceDate = since,
                        UntilDate = since.AddDays(3),
                        Page = page,
                        PerPage = PerPage,
                    }, o, t), ct);
                    foreach (var u in batch.Select(b => b.Usage).Where(u => u.CreatedAt is { } at && DateOnly.FromDateTime(at.Date) == day))
                    {
                        row.Entries.Add(new UsageEntryDto { Id = u.Id, Quantity = QuantityOf(u.Quantity), Memo = u.Memo, CreatedAt = u.CreatedAt });
                    }
                    if (batch.Count < PerPage) break;
                    if (page == MaxPages) dto.Truncated = true;
                }
                row.TotalQuantity = row.Entries.Sum(e => e.Quantity);
                dto.Components.Add(row);
            }
            dto.TotalQuantity = dto.Components.Sum(c => c.TotalQuantity);
            return dto;
        });
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        bool dash = false;
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')) { sb.Append(ch); dash = false; }
            else if (!dash && sb.Length > 0) { sb.Append('-'); dash = true; }
        }
        return sb.ToString().Trim('-');
    }
}
