using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record). A shopper is a Maxio customer whose
/// <c>reference</c> is the JWT user name; every subscription operation checks that the subscription's customer
/// reference is the caller.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<BillingService> _logger;
    private bool? _relationshipInvoicing;

    public BillingService(MaxioAdvancedBillingClient client, ILogger<BillingService> logger)
    {
        _client = client;
        _logger = logger;
    }

    public static string FamilyHandleForBrand(int brandId) => $"eshop-brand-{brandId}";

    // ---------------------------------------------------------------- plans

    public Task<PlanListDto> ListPlansAsync(CancellationToken ct) => Bounded(ct, async token =>
    {
        var result = new PlanListDto();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { result.Truncated = true; break; }
            var products = await Run(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: token));
            if (products.Count == 0) break;
            result.Plans.AddRange(products.Select(p => p.Product).Where(p => p is not null && p.ArchivedAt is null).Select(p => ToPlan(p!)));
        }
        return result;
    });

    public Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, int brandId, string brandName, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var family = await EnsureFamilyAsync(brandId, brandName, token);
            var handle = await FreeHandleAsync(name, token);
            var cents = (long)Math.Round(monthlyPrice * 100m, MidpointRounding.AwayFromZero);
            var response = await Run<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = name,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            // plans are subscribed to without card details
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: token),
                e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null));
            return ToPlan(response.Product);
        });

    private async Task<ProductFamily> EnsureFamilyAsync(int brandId, string brandName, CancellationToken token)
    {
        var handle = FamilyHandleForBrand(brandId);
        var known = await FindFamilyAsync(handle, token);
        if (known is not null) return known;

        try
        {
            var created = await Run<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle },
                    },
                }, cancellationToken: token),
                e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null));
            return created.ProductFamily!;
        }
        catch (BillingException)
        {
            // Lost a race with a concurrent create of the same family (handle is unique): read it back.
            return await FindFamilyAsync(handle, token) ?? throw new BillingException(502, "The brand could not be mapped to a product family.");
        }
    }

    /// <summary>A plan handle derived from its name, made unique on the site (subscribers address plans by handle).</summary>
    private async Task<string> FreeHandleAsync(string name, CancellationToken token)
    {
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        if (slug.Length == 0) slug = "plan";
        if (slug.Length > 60) slug = slug[..60].TrimEnd('-');
        var candidate = slug;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await Run(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = candidate }, cancellationToken: token));
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                return candidate; // free
            }
            candidate = slug + "-" + Guid.NewGuid().ToString("N")[..6];
        }
        return candidate;
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken token)
    {
        var families = await Run(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: token));
        return families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f?.Id is not null && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------- currency prices

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            currency = currency.Trim().ToUpperInvariant();
            var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is the site's own currency; the plan's own price is already in it.");
            if (site.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
                throw new BillingException(422, $"The billing site has not enabled {currency}; enable it in the site's currency settings first.");
            var product = (await Run(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(409, "The plan has no default price point to price in another currency.");

            var points = await Run(() => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            {
                ProductId = planId,
                CurrencyPrices = true,
                PerPage = 200,
            }, cancellationToken: token));
            var point = points.PricePoints.FirstOrDefault(p => p.Id == pricePointId)
                ?? throw new BillingException(409, "The plan's default price point could not be found.");

            var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            CurrencyPrice? result;
            if (existing?.Id is int existingId)
            {
                result = await UpdatePriceAsync(pricePointId, existingId, price, token);
            }
            else
            {
                var created = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                // The create call only takes whole units; the exact price is applied by the update below.
                                new CreateProductCurrencyPrice
                                {
                                    Currency = currency,
                                    Price = (int)Math.Ceiling(price),
                                    Role = CurrencyPriceRole.Baseline,
                                },
                            },
                        },
                    }, cancellationToken: token),
                    e => ErrorMap(e.TryGetErrorArrayMapResponse1(out var b) ? b : null));
                result = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (result?.Id is int newId && (decimal)(result.Price ?? 0) != price)
                    result = await UpdatePriceAsync(pricePointId, newId, price, token);
            }

            return new CurrencyPriceDto
            {
                PlanId = planId,
                PricePointId = pricePointId,
                Currency = currency,
                Price = (decimal)(result?.Price ?? (double)price),
                FormattedPrice = result?.FormattedPrice,
            };
        });

    private async Task<CurrencyPrice?> UpdatePriceAsync(int pricePointId, int currencyPriceId, decimal price, CancellationToken token)
    {
        var updated = await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } },
                },
            }, cancellationToken: token),
            e => ErrorMap(e.TryGetErrorArrayMapResponse1(out var b) ? b : null));
        return updated.CurrencyPrices.FirstOrDefault(c => c.Id == currencyPriceId);
    }

    // ---------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> SubscribeAsync(string user, string planHandle, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var product = await ReadPlanAsync(planHandle, token);
            var customer = await EnsureCustomerAsync(user, token);

            // A repeat of the same request answers with the subscription the shopper already holds on that plan.
            var existing = await Run(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: token));
            var live = existing.Select(s => s.Subscription)
                .FirstOrDefault(s => s?.Product?.Id == product.Id && !IsEnded(s));
            if (live is not null) return ToDto(live);

            var method = await CollectionMethodAsync(token);
            var reference = "eshop-" + Guid.NewGuid().ToString("N");
            try
            {
                var created = await Run<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = product.Handle,
                                CustomerId = customer.Id,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: token),
                    e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null));
                return ToDto(created.Subscription);
            }
            catch (BillingException ex) when (ex.StatusCode is 502 or 503 or 504)
            {
                // The write may have landed: look it up by the reference we sent before reporting anything.
                var found = await FindByReferenceAsync(reference, token);
                if (found is not null) return ToDto(found);
                throw;
            }
        });

    public Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        Bounded(ct, async token => ToDto(await OwnedAsync(user, id, token)));

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var sub = await OwnedAsync(user, id, token);
            if (IsOnHold(sub)) return ToDto(sub);
            if (IsEnded(sub)) throw new BillingException(409, "The subscription is cancelled; restart it before pausing.");
            return await ChangeAsync(user, id, IsOnHold, async () =>
                (await Run<SubscriptionResponse, PauseSubscriptionError>(
                    () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, cancellationToken: token),
                    e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null))).Subscription, token);
        });

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var sub = await OwnedAsync(user, id, token);
            if (!IsOnHold(sub))
            {
                if (IsEnded(sub)) throw new BillingException(409, "The subscription is cancelled; restart it instead of resuming.");
                return ToDto(sub); // not paused: already running
            }
            return await ChangeAsync(user, id, s => !IsOnHold(s), async () =>
                (await Run<SubscriptionResponse, ResumeSubscriptionError>(
                    () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                    e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null))).Subscription, token);
        });

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var sub = await OwnedAsync(user, id, token);
            if (IsCanceled(sub)) return ToDto(sub);
            return await ChangeAsync(user, id, IsCanceled, async () =>
                (await Run<SubscriptionResponse, CancelSubscriptionError>(
                    () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, cancellationToken: token),
                    e => e.TryGetCancelSubscriptionErrorResponse(out _) ? "The subscription could not be cancelled." : null)).Subscription, token);
        });

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var sub = await OwnedAsync(user, id, token);
            if (!NeedsRestart(sub)) return ToDto(sub); // not cancelled: nothing to restart
            return await ChangeAsync(user, id, s => !NeedsRestart(s), async () =>
                (await Run<SubscriptionResponse, ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id, Body = new ReactivateSubscriptionRequest() }, cancellationToken: token),
                    e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null))).Subscription, token);
        });

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string planHandle, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var product = await ReadPlanAsync(planHandle, token);
            var sub = await OwnedAsync(user, id, token);
            if (sub.Product?.Id == product.Id) return ToDto(sub); // already on that plan
            return await SwitchCoreAsync(user, sub, product, token);
        });

    // ----------------------------------------------------------------- usage

    public Task<UsageDto> UsageAsync(string user, int id, DateOnly date, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            await OwnedAsync(user, id, token);
            var components = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));

            var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1); // until_date is midnight of its date, so it excludes later usage that day
            var result = new UsageDto { SubscriptionId = id, Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

            foreach (var component in components.Select(c => c.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
            {
                decimal total = 0;
                for (var page = 1; ; page++)
                {
                    if (page > MaxPages) { result.Truncated = true; break; }
                    var usages = await Run(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = component!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200,
                    }, cancellationToken: token));
                    if (usages.Count == 0) break;
                    total += usages.Select(u => u.Usage).Where(u => u is not null).Sum(u => QuantityOf(u!));
                }
                result.Components.Add(new UsageComponentDto
                {
                    ComponentId = component!.ComponentId,
                    Name = component.Name,
                    UnitName = component.UnitName,
                    Quantity = total,
                });
            }
            return result;
        });

    private static decimal QuantityOf(Usage usage)
    {
        if (usage.Quantity is null) return 0;
        if (usage.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        if (usage.Quantity.TryGetInt(out var i)) return i;
        return 0;
    }

    // ------------------------------------------------------- next billing date

    public Task<NextBillingDateDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var sub = await ReadAsync(id, token);
            if (IsEnded(sub)) throw new BillingException(409, "The subscription is cancelled, so it is not billed; restart it first.");
            if (IsOnHold(sub)) throw new BillingException(409, "The subscription is paused, so it is not billed; resume it first.");

            // Maxio reads a date as noon in the site's time zone; subscription timestamps carry that zone's offset.
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
            var nextBillingAt = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
            if (nextBillingAt <= DateTimeOffset.UtcNow)
                throw new BillingException(400, "The next billing date must be in the future.");

            var updated = await Run<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = nextBillingAt } },
                }, cancellationToken: token),
                e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null));

            // The response does not echo next_billing_at: the billing date is the end of the current period.
            var fresh = await ReadAsync(id, token);
            var actual = fresh.CurrentPeriodEndsAt ?? updated.Subscription.CurrentPeriodEndsAt;
            if (actual is null || DateOnly.FromDateTime(actual.Value.DateTime) != date)
                throw new BillingException(502, $"Maxio recorded the next billing date as {actual:yyyy-MM-dd}, not {date:yyyy-MM-dd}.");
            return new NextBillingDateDto
            {
                SubscriptionId = id,
                NextBillingDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                State = fresh.State?.Value,
            };
        });

    // --------------------------------------------------------------- helpers

    private async Task<SubscriptionDto> SwitchCoreAsync(string user, Subscription sub, Product product, CancellationToken token)
    {
        var id = sub.Id!.Value;
        if (!IsEnded(sub))
        {
            // Live subscription: Maxio's product migration puts it on the new plan.
            return await ChangeAsync(user, id, s => s.Product?.Id == product.Id, async () =>
                (await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = product.Handle },
                        },
                    }, cancellationToken: token),
                    e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null))).Subscription, token);
        }

        // Cancelled subscription: migration is for live subscriptions, so change the product on the cancelled
        // subscription and reactivate it, which leaves the shopper on the new plan.
        await Run<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = product.Handle } },
            }, cancellationToken: token),
            e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null));
        return await ChangeAsync(user, id, s => !NeedsRestart(s), async () =>
            (await Run<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id, Body = new ReactivateSubscriptionRequest() }, cancellationToken: token),
                e => ErrorList(e.TryGetErrorListResponse1(out var b) ? b : null))).Subscription, token);
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken token)
    {
        try
        {
            return (await Run(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token))).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    private async Task<SubscriptionDto> ChangeAsync(string user, int id, Func<Subscription, bool> reached, Func<Task<Subscription>> operation, CancellationToken token)
    {
        try
        {
            return ToDto(await operation());
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 503 or 504)
        {
            // A repeat, a resent write or a lost answer: if the subscription is where the caller wanted it, that is success.
            Subscription fresh;
            try { fresh = await OwnedAsync(user, id, token); }
            catch (BillingException) { throw ex; }
            if (reached(fresh)) return ToDto(fresh);
            throw;
        }
    }

    private async Task<Subscription> OwnedAsync(string user, int id, CancellationToken token)
    {
        var sub = await ReadAsync(id, token);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Product> ReadPlanAsync(string handle, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "The plan handle is required.");
        try
        {
            var product = (await Run(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle.Trim() }, cancellationToken: token))).Product;
            if (product.ArchivedAt is not null) throw new BillingException(404, "Plan not found.");
            return product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Plan not found.");
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string user, CancellationToken token)
    {
        try
        {
            return (await Run(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: token))).Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { }

        var email = user.Contains('@') ? user : user + "@eshop.local";
        var first = email[..email.IndexOf('@')];
        try
        {
            return (await Run<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = user },
                    },
                }, cancellationToken: token), null)).Customer;
        }
        catch (BillingException)
        {
            // A concurrent request may have created the same shopper: read it back before giving up.
            return (await Run(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: token))).Customer;
        }
    }

    private async Task<CollectionMethod> CollectionMethodAsync(CancellationToken token)
    {
        _relationshipInvoicing ??= (await Run(() => _client.Sites.ReadSite(cancellationToken: token))).Site.RelationshipInvoicingEnabled == true;
        // No card on file: bill by invoice (statements sites) or remittance (relationship invoicing sites).
        return _relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken token)
    {
        try
        {
            return (await Run<SubscriptionResponse, FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: token), null)).Subscription;
        }
        catch (BillingException) { return null; }
    }

    private static bool IsCanceled(Subscription s) => s.State == SubscriptionState.Canceled;
    private static bool IsEnded(Subscription? s) => s?.State == SubscriptionState.Canceled || s?.State == SubscriptionState.Expired;
    private static bool IsOnHold(Subscription s) => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused;
    private static bool NeedsRestart(Subscription s) => IsEnded(s) || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded;

    private static PlanDto ToPlan(Product p)
    {
        int? brandId = null;
        var h = p.ProductFamily?.Handle;
        if (h is not null && h.StartsWith("eshop-brand-", StringComparison.Ordinal) && int.TryParse(h["eshop-brand-".Length..], out var b)) brandId = b;
        return new PlanDto
        {
            PlanId = p.Id ?? 0,
            Handle = p.Handle,
            Name = p.Name,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            Interval = p.Interval is null ? null : $"{p.Interval} {p.IntervalUnit?.Value}",
            BrandId = brandId,
            Brand = p.ProductFamily?.Name,
        };
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        var balance = s.BalanceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PlanId = s.Product?.Id,
            Paid = balance <= 0,
            BalanceInCents = balance,
            NextBillingAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
            OnHoldAt = s.OnHoldAt,
        };
    }

    private static string? ErrorList(ErrorListResponse1? body) =>
        body is null ? null : string.Join("; ", body.Errors);

    private static string? ErrorMap(ErrorArrayMapResponse1? body) =>
        body?.Errors is null ? null : string.Join("; ", body.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    /// <summary>Bounds the whole call (every SDK call it makes), not just one attempt.</summary>
    private static async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time; the outcome is unknown.");
        }
    }

    /// <summary>Operations that throw <c>ApiException&lt;RawError&gt;</c>, or whose typed error body is not read.</summary>
    private static async Task<T> Run<T>(Func<Task<T>> op)
    {
        try { return await op(); }
        catch (SdkException ex) { throw Translate(ex); }
    }

    /// <summary>Operations with a typed error: the body is read where its concrete type is known.</summary>
    private static async Task<T> Run<T, TError>(Func<Task<T>> op, Func<TError, string?>? describe) where TError : ApiError
    {
        try { return await op(); }
        catch (ApiException<TError> ex)
        {
            var reason = describe?.Invoke(ex.Error);
            if (reason is null && ex.Error.TryGetRawError(out var raw)) reason = Trim(raw.ReadAsString());
            throw Fail((int)ex.StatusCode, reason, ex);
        }
        catch (SdkException ex) { throw Translate(ex); }
    }

    private static BillingException Translate(SdkException ex) => ex switch
    {
        ApiException<RawError> raw => Fail((int)raw.StatusCode, Trim(raw.Error.ReadAsString()), ex),
        ResponseDeserializationException d => new BillingException(502, "The billing system returned a response that could not be processed.", d),
        ApiException api => Fail((int)api.StatusCode, null, ex),
        SdkTimeoutException => new BillingException(504, "The billing system did not answer in time; the outcome is unknown.", ex),
        SdkConnectionException => new BillingException(503, "The billing system is unreachable; the outcome is unknown.", ex),
        AuthSchemeException => new BillingException(502, "The billing system rejected our credentials.", ex),
        _ => new BillingException(502, "Billing system error.", ex),
    };

    private static BillingException Fail(int status, string? reason, Exception inner) => status switch
    {
        404 => new BillingException(404, "Not found in the billing system.", inner),
        400 or 409 or 422 => new BillingException(422, reason ?? "The billing system refused the request.", inner),
        401 or 403 => new BillingException(502, "The billing system rejected our credentials.", inner),
        429 => new BillingException(503, "The billing system is busy; try again shortly.", inner),
        _ => new BillingException(502, "The billing system failed to process the request.", inner),
    };

    private static string? Trim(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length > 300 ? text[..300] : text;
}
