using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An answer the app gives when it cannot carry out a request: a 4xx (or 5xx) status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public record PlanDto(int Id, string Handle, string Name, string? Brand, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, int? PlanId, bool Paid,
    long? BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);
public record UsageComponentDto(int? ComponentId, string? ComponentHandle, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);
public record UsageResponseDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDto(int SubscriptionId, DateTimeOffset? NextBillingAt, DateTimeOffset? NextAssessmentAt);

/// <summary>
/// All calls to Maxio (the billing system of record) go through here; every SDK failure is turned into a
/// <see cref="BillingException"/> carrying a caller-safe status and reason.
/// </summary>
public class BillingService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();
    // Writes are never resent by the SDK on a 5xx/timeout (POST); for the rest a resend of the same state assertion is harmless.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- shopper features

    public Task<PlansResponse> ListPlansAsync(CancellationToken ct) => Run(async token =>
    {
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: token);
            plans.AddRange(batch.Where(b => !string.IsNullOrEmpty(b.Product?.Handle)).Select(b => ToPlan(b.Product)));
            if (batch.Count < PER_PAGE) { truncated = false; break; }
        }
        return new PlansResponse(plans, truncated);
    }, ct);

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        return Locked(user, () => Run(async token =>
        {
            var product = await ReadProductByHandle(planHandle.Trim(), token);
            var customerId = await EnsureCustomer(user, token);

            // A repeated request for a plan the shopper already holds returns that subscription instead of billing twice.
            var existing = await FindActiveSubscription(customerId, product.Handle!, token);
            if (existing != null) return await ToDto(existing, token);

            var relationship = (await _client.Sites.ReadSite(cancellationToken: token)).Site.RelationshipInvoicingEnabled == true;
            var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = product.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = relationship ? CollectionMethod.Remittance : CollectionMethod.Invoice
                    }
                }
            }, NoRetry, token);
            return await ToDto(created.Subscription, token);
        }, ct));
    }

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct) => Run(async token =>
        await ToDto(await LoadOwned(user, id, token), token), ct);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => Run(async token =>
    {
        var sub = await LoadOwned(user, id, token);
        if (State(sub) == "on_hold") return await ToDto(sub, token);
        var r = await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, token);
        return await ToDto(r.Subscription, token);
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => Run(async token =>
    {
        var sub = await LoadOwned(user, id, token);
        if (State(sub) is "active" or "trialing") return await ToDto(sub, token);
        var r = await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, token);
        return await ToDto(r.Subscription, token);
    }, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => Run(async token =>
    {
        var sub = await LoadOwned(user, id, token);
        if (State(sub) == "canceled") return await ToDto(sub, token);
        var r = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token);
        return await ToDto(r.Subscription, token);
    }, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => Run(async token =>
    {
        var sub = await LoadOwned(user, id, token);
        if (State(sub) is "active" or "trialing") return await ToDto(sub, token);
        var r = await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            // Restarting inside the period it was canceled in continues that period instead of billing it a second time.
            Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
        }, cancellationToken: token);
        return await ToDto(r.Subscription, token);
    }, ct);

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        return Run(async token =>
        {
            var sub = await LoadOwned(user, id, token);
            var target = await ReadProductByHandle(planHandle.Trim(), token);
            var state = State(sub);
            var already = string.Equals(sub.Product?.Handle, target.Handle, StringComparison.Ordinal);

            Subscription result = sub;
            if (state is "active" or "trialing")
            {
                if (!already)
                {
                    // Keep the billing period; Maxio prorates the difference instead of charging the full new price.
                    result = (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = target.Handle, PreservePeriod = true }
                        }
                    }, NoRetry, token)).Subscription;
                }
            }
            else
            {
                if (!already)
                {
                    result = (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target.Handle } }
                    }, cancellationToken: token)).Subscription;
                }
                if (state == "canceled")
                {
                    // A canceled subscription is put on the new plan and brought back to life on it.
                    result = (await _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: token)).Subscription;
                }
            }

            // Switching must leave the shopper on the new plan: confirm with a fresh read.
            var after = await ReadSubscription(id, token);
            if (!string.Equals(after.Product?.Handle, target.Handle, StringComparison.Ordinal))
                throw new BillingException(409, "The subscription could not be moved to the requested plan.");
            return await ToDto(after, token);
        }, ct);
    }

    public Task<UsageResponseDto> UsageAsync(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be in the form YYYY-MM-DD.");
        return Run(async token =>
        {
            await LoadOwned(user, id, token);
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token);
            var metered = components.Select(c => c.Component)
                .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

            var since = new DateTimeOffset(DateTime.SpecifyKind(day, DateTimeKind.Unspecified), TimeSpan.Zero);
            var until = since.AddDays(1);
            var truncated = false;
            var result = new List<UsageComponentDto>();
            foreach (var c in metered)
            {
                var entries = new List<UsageEntryDto>();
                decimal total = 0;
                var done = false;
                for (var page = 1; page <= MAX_PAGES && !done; page++)
                {
                    var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PER_PAGE
                    }, cancellationToken: token);
                    foreach (var u in batch.Select(b => b.Usage))
                    {
                        // The usage belongs to the day it was recorded on (site-local date carried by the timestamp).
                        if (u.CreatedAt != null && u.CreatedAt.Value.Date != day.Date) continue;
                        string? q = null;
                        if (u.Quantity != null)
                        {
                            if (u.Quantity.TryGetString(out var qs)) q = qs;
                            else if (u.Quantity.TryGetInt(out var qi)) q = qi.ToString(CultureInfo.InvariantCulture);
                        }
                        if (q != null && decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                        entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, q, u.Memo));
                    }
                    if (batch.Count < PER_PAGE) done = true;
                    else if (page == MAX_PAGES) truncated = true;
                }
                result.Add(new UsageComponentDto(c!.ComponentId, c.ComponentHandle, total, entries));
            }
            return new UsageResponseDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
        }, ct);
    }

    // ---------------------------------------------------------------- staff features

    public Task<PlanDto> AddPlanAsync(string? name, decimal? monthlyPrice, int? brandId, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null) throw new BillingException(400, "monthlyPrice is required.");
        var cents = ToCents(monthlyPrice.Value);
        if (brandId is null && string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brandId is required.");
        return Run(async token =>
        {
            var brands = await _brands.ListAsync(token);
            var catalogBrand = brandId != null
                ? brands.FirstOrDefault(b => b.Id == brandId)
                : brands.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (catalogBrand == null) throw new BillingException(422, "The brand is not one of the brands in the catalog.");

            var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: token);
            var family = families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && string.Equals(f.Name, catalogBrand.Brand, StringComparison.OrdinalIgnoreCase));
            if (family == null)
            {
                family = (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = catalogBrand.Brand } }
                }, NoRetry, token)).ProductFamily;
            }

            var handle = Slug(catalogBrand.Brand) + "-" + Slug(name);
            // A repeated request finds the plan it already created, by its handle.
            try
            {
                var existing = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token)).Product;
                if (existing.PriceInCents == cents) return ToPlan(existing);
                throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for this brand with a different price.");
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

            var created = await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = family!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        Handle = handle,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, NoRetry, token);
            return ToPlan(created.Product);
        }, ct);
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO currency code.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();
        return Run(async token =>
        {
            var product = await ReadProductById(planId, token);
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(409, "The plan has no default price point to price in another currency.");

            var existing = await ReadCurrencyPrices(planId, pricePointId, token);
            var match = existing.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline)
                        ?? existing.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (match?.Id != null)
            {
                await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = match.Id.Value, Price = (double)price.Value }]
                    }
                }, cancellationToken: token);
            }
            else
            {
                await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }]
                    }
                }, NoRetry, token);
                // The create call takes an integer; set the exact amount through the update call.
                {
                    var created = (await ReadCurrencyPrices(planId, pricePointId, token))
                        .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                    if (created?.Id != null)
                        await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = created.Id.Value, Price = (double)price.Value }] }
                        }, cancellationToken: token);
                }
            }

            var after = (await ReadCurrencyPrices(planId, pricePointId, token))
                .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, code, after?.Price != null ? (decimal)after.Price.Value : price.Value);
        }, ct);
    }

    public Task<NextBillingDto> SetNextBillingDateAsync(int subscriptionId, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date))
            throw new BillingException(400, "nextBillingDate is required.");
        DateTimeOffset when;
        if (DateTime.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
            when = new DateTimeOffset(dateOnly.Year, dateOnly.Month, dateOnly.Day, 12, 0, 0, TimeSpan.Zero);
        else if (!DateTimeOffset.TryParse(date.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out when))
            throw new BillingException(400, "nextBillingDate must be a date (YYYY-MM-DD) or an ISO-8601 timestamp.");
        if (when <= DateTimeOffset.UtcNow)
            throw new BillingException(400, "nextBillingDate must be in the future.");

        return Run(async token =>
        {
            var sub = await ReadSubscription(subscriptionId, token);
            if (State(sub) is "canceled" or "expired")
                throw new BillingException(409, "A canceled subscription is not billed; restart it before setting a billing date.");
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
            }, cancellationToken: token);
            var after = await ReadSubscription(subscriptionId, token);
            return new NextBillingDto(subscriptionId, after.CurrentPeriodEndsAt, after.NextAssessmentAt);
        }, ct);
    }

    // ---------------------------------------------------------------- helpers

    private static string? State(Subscription s) => s.State?.Value;

    private static PlanDto ToPlan(Product p) => new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.ProductFamily?.Name,
        p.PriceInCents ?? 0, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value);

    private static long ToCents(decimal price)
    {
        if (price <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice can have at most two decimal places.");
        return (long)cents;
    }

    private static string Slug(string s)
    {
        var chars = s.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<Product> ReadProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, $"There is no plan with handle '{handle}'.");
        }
    }

    private async Task<Product> ReadProductById(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = id }, cancellationToken: ct)).Product;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, $"There is no plan with id {id}.");
        }
    }

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPrices(int productId, int pricePointId, CancellationToken ct)
    {
        var pp = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = productId,
            PricePointId = pricePointId,
            CurrencyPrices = true
        }, cancellationToken: ct);
        return pp.PricePoint.CurrencyPrices ?? [];
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    /// <summary>A shopper only ever sees their own subscriptions: ownership is the Maxio customer reference = the JWT user name.</summary>
    private async Task<Subscription> LoadOwned(string user, int id, CancellationToken ct)
    {
        var sub = await ReadSubscription(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        try
        {
            var found = (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct)).Customer;
            if (found.Id != null) return found.Id.Value;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

        var appUser = await _userManager.FindByNameAsync(user);
        var email = !string.IsNullOrWhiteSpace(appUser?.Email) ? appUser!.Email! : user.Contains('@') ? user : user + "@example.com";
        var first = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = user }
            }
        }, NoRetry, ct);
        return created.Customer.Id ?? throw new BillingException(502, "Billing system did not return the customer.");
    }

    private async Task<Subscription?> FindActiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            var hit = batch.Select(b => b.Subscription).FirstOrDefault(s =>
                s != null && s.Product?.Handle == planHandle && State(s) is not ("canceled" or "expired"));
            if (hit != null) return hit;
            if (batch.Count < PER_PAGE) return null;
        }
        throw new BillingException(503, "Could not verify existing subscriptions; try again later.");
    }

    /// <summary>paid = the shopper owes nothing: no outstanding balance and no open invoice with an amount due.</summary>
    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        if (s.Id == null) throw new BillingException(502, "Billing system returned a subscription without an id.");
        if (s.BalanceInCents == null) throw new BillingException(502, "Billing system did not report the subscription balance.");
        var paid = s.BalanceInCents.Value == 0;
        if (paid)
        {
            for (var page = 1; page <= MAX_PAGES && paid; page++)
            {
                var invoices = await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PER_PAGE
                }, cancellationToken: ct);
                if (invoices.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0))
                    paid = false;
                else if (invoices.Invoices.Count < PER_PAGE) break;
                else if (page == MAX_PAGES) throw new BillingException(503, "Could not determine whether the subscription is paid; try again later.");
            }
        }
        return new SubscriptionDto(s.Id.Value, State(s), s.Product?.Handle, s.Product?.Name, s.Product?.Id, paid,
            s.BalanceInCents, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    // One shopper's subscribe requests are serialised inside this process (not a cross-instance guard).
    private static async Task<T> Locked<T>(string key, Func<Task<T>> work)
    {
        var gate = UserLocks.GetOrAdd(key.ToLowerInvariant(), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try { return await work(); }
        finally { gate.Release(); }
    }

    /// <summary>Bounds the whole call and translates every SDK failure to a BillingException.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            var reason = Describe(ex);
            _logger.LogWarning("Maxio answered {Status} to {Method} {Uri}: {Reason}", (int)ex.StatusCode, ex.Method, ex.RequestUri?.AbsolutePath, reason);
            throw Translate(ex, reason);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time; the request may or may not have been applied. Check the subscription before retrying.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable; the request may or may not have been applied.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unusable");
            throw new BillingException(502, "The billing system is unavailable.");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio SDK failure");
            throw new BillingException(502, "The billing system is unavailable.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time; the request may or may not have been applied.");
        }
    }

    private static BillingException Translate(ApiException ex, string reason)
    {
        var status = (int)ex.StatusCode;
        return status switch
        {
            404 => new BillingException(404, Reason(reason, "Not found."), ex),
            409 or 422 => new BillingException(status, Reason(reason, "The billing system refused the request."), ex),
            >= 400 and < 500 and not (401 or 403 or 429) => new BillingException(status, Reason(reason, "The billing system refused the request."), ex),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", ex),
            _ => new BillingException(502, "The billing system is unavailable.", ex)
        };
    }

    private static string Reason(string reason, string fallback) => string.IsNullOrWhiteSpace(reason) ? fallback : reason;

    private static string Describe(ApiException ex)
    {
        static string Raw(ApiError e) => e.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : "";
        static string List(bool ok, ErrorListResponse1? b, ApiError e) => ok && b != null ? string.Join("; ", b.Errors) : Raw(e);
        static string Map(bool ok, ErrorArrayMapResponse1? b, ApiError e) =>
            ok && b?.Errors != null ? string.Join("; ", b.Errors.Select(kv => kv.Key + ": " + string.Join(", ", Flatten(kv.Value).Distinct()))) : Raw(e);
        static IEnumerable<string> Flatten(System.Text.Json.JsonElement v) =>
            v.ValueKind == System.Text.Json.JsonValueKind.Array ? v.EnumerateArray().Select(x => x.ToString()) : new[] { v.ToString() };
        static string Trim(string s) => s.Length > 300 ? s[..300] : s;

        try
        {
            return ex switch
            {
                ApiException<RawError> r => Trim(r.Error.ReadAsString()),
                ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<MigrateSubscriptionProductError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var b), b, e.Error),
                ApiException<CreateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var b), b, e.Error),
                ApiException<UpdateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var b), b, e.Error),
                ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b)
                    ? Trim(System.Text.Json.JsonSerializer.Serialize(b.Errors)) : Raw(e.Error),
                ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var b)
                    ? Trim(System.Text.Json.JsonSerializer.Serialize(b)) : Raw(e.Error),
                _ => ""
            };
        }
        catch (Exception)
        {
            return "";
        }
    }
}
