using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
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

public record ListPlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents,
    bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, bool InvoiceListTruncated);

public record SubscriptionSummaryDto(int? Id, string? State, string? PlanHandle, DateTimeOffset? CurrentPeriodEndsAt);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, decimal TotalQuantity, List<UsageEntryDto> Usages);

public record UsageForDayResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice, string? Role);

/// <summary>Billing features. Maxio is the system of record; nothing is stored locally except write claims.</summary>
public class BillingService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioFacade _facade;
    private readonly SubscribablePlans _plans;
    private readonly WriteClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioFacade facade, SubscribablePlans plans, WriteClaims claims,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _facade = facade;
        _plans = plans;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    private static string? UserName(HttpContext http) => http.User.Identity?.Name;

    // ---------------------------------------------------------------- 1. plans
    public Task<IResult> ListPlans(HttpContext http) => _facade.RunAsync(http, async (client, ct) =>
    {
        var (plans, truncated) = await _plans.ListAsync(client, ct);
        return Results.Ok(new ListPlansResponse(plans.Select(SubscribablePlans.ToDto).ToList(), truncated));
    });

    // ---------------------------------------------------------------- 2. subscribe
    public Task<IResult> Subscribe(HttpContext http, string? planHandle) => _facade.RunAsync(http, async (client, ct) =>
    {
        var user = UserName(http) ?? throw new MaxioProblem(401, "Sign in to subscribe.");
        var plan = await _plans.RequireAsync(client, planHandle, ct);

        var claimKey = $"sub:{user}:{plan.Handle}";
        var reference = "eshop-" + Guid.NewGuid().ToString("N");
        if (!await _claims.TryClaimAsync(claimKey, reference, ct))
            throw new MaxioProblem(409, "A subscription request for this plan is already in progress.");

        var unknownOutcome = false;
        try
        {
            await EnsureCustomerAsync(client, user, ct);
            var site = await client.Sites.ReadSite(cancellationToken: ct);
            var method = site.Site.RelationshipInvoicingEnabled == true
                ? CollectionMethod.Remittance
                : CollectionMethod.Invoice;
            try
            {
                var created = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerReference = user,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, NoRetry, ct);
                var sub = created.Subscription!;
                return Results.Created($"api/subscriptions/{sub.Id}", Summary(sub));
            }
            catch (SdkConnectionException)
            {
                // The write may have landed: settle it by looking the subscription up by our reference.
                var found = await FindByReferenceAsync(client, reference);
                if (found != null) return Results.Created($"api/subscriptions/{found.Id}", Summary(found));
                unknownOutcome = true;
                throw new MaxioProblem(409, "The outcome of the subscription request is unknown; check your subscriptions before trying again.");
            }
        }
        finally
        {
            // An unknown outcome keeps its claim (it expires) so a duplicate cannot be sent meanwhile.
            if (!unknownOutcome) await _claims.ReleaseAsync(claimKey);
        }
    });

    private async Task<Subscription?> FindByReferenceAsync(MaxioAdvancedBillingClient client, string reference)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var found = await client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: cts.Token);
            return found.Subscription;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not settle subscription {Reference}", reference);
            return null;
        }
    }

    private async Task EnsureCustomerAsync(MaxioAdvancedBillingClient client, string user, CancellationToken ct)
    {
        if (await FindCustomerAsync(client, user, ct) != null) return;

        var claimKey = $"cust:{user}";
        if (!await _claims.TryClaimAsync(claimKey, user, ct))
        {
            // Somebody else is creating it: wait for it to show up.
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500, ct);
                if (await FindCustomerAsync(client, user, ct) != null) return;
            }
            throw new MaxioProblem(409, "Your customer record is being created, try again shortly.");
        }
        try
        {
            var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
            var email = user.Contains('@') ? user : $"{user}@example.invalid";
            try
            {
                await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user },
                    },
                }, NoRetry, ct);
            }
            catch (SdkConnectionException)
            {
                if (await FindCustomerAsync(client, user, ct) == null) throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    private static async Task<Customer?> FindCustomerAsync(MaxioAdvancedBillingClient client, string reference, CancellationToken ct)
    {
        try
        {
            var r = await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer;
        }
        catch (ApiException<RawError> ex) when (MaxioFacade.IsNotFound(ex))
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 3. subscription page
    public Task<IResult> GetSubscription(HttpContext http, int subscriptionId) => _facade.RunAsync(http, async (client, ct) =>
    {
        var sub = await LoadOwnedAsync(client, http, subscriptionId, ct);

        var invoicesTruncated = false;
        var owesOnInvoice = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { invoicesTruncated = true; break; }
            var invoices = await client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PER_PAGE,
            }, cancellationToken: ct);
            if (invoices.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0))
            {
                owesOnInvoice = true;
                break;
            }
            if (invoices.Invoices.Count < PER_PAGE) break;
        }

        if (sub.BalanceInCents == null)
            throw new MaxioProblem(409, "The balance of this subscription is not available.");

        // An unfinished walk of the open invoices cannot prove that nothing is owed.
        var paid = sub.BalanceInCents == 0 && !owesOnInvoice && !invoicesTruncated;
        return Results.Ok(new SubscriptionDto(sub.Id, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name,
            sub.BalanceInCents, paid, sub.CurrentPeriodEndsAt, sub.CanceledAt, invoicesTruncated));
    });

    // ---------------------------------------------------------------- 4/5. state changes
    public Task<IResult> Pause(HttpContext http, int id) => Transition(http, id,
        (c, ct) => c.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
        s => s.State == SubscriptionState.OnHold);

    public Task<IResult> Resume(HttpContext http, int id) => Transition(http, id,
        (c, ct) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
        s => s.State != SubscriptionState.OnHold);

    public Task<IResult> Cancel(HttpContext http, int id) => Transition(http, id,
        (c, ct) => c.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
        s => s.State == SubscriptionState.Canceled);

    // Restart keeps any balance owed: reactivating must not forgive it.
    public Task<IResult> Restart(HttpContext http, int id) => Transition(http, id,
        (c, ct) => c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
        }, cancellationToken: ct),
        s => s.State != SubscriptionState.Canceled);

    private Task<IResult> Transition(HttpContext http, int id,
        Func<MaxioAdvancedBillingClient, CancellationToken, Task<SubscriptionResponse>> action,
        Func<Subscription, bool> reached) => _facade.RunAsync(http, async (client, ct) =>
    {
        await LoadOwnedAsync(client, http, id, ct);
        try
        {
            var r = await action(client, ct);
            return Results.Ok(Summary(r.Subscription!));
        }
        catch (SdkConnectionException)
        {
            return await SettleAsync(client, id, reached, ct);
        }
    });

    /// <summary>After a connection failure on a write: re-read the subscription and report what is true.</summary>
    private static async Task<IResult> SettleAsync(MaxioAdvancedBillingClient client, int id, Func<Subscription, bool> reached, CancellationToken ct)
    {
        try
        {
            var now = (await client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription!;
            if (reached(now)) return Results.Ok(Summary(now));
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException) { }
        throw new MaxioProblem(409, "The outcome of the request is unknown; check the subscription before trying again.");
    }

    // ---------------------------------------------------------------- 6. switch plan
    public Task<IResult> Switch(HttpContext http, int id, string? planHandle) => _facade.RunAsync(http, async (client, ct) =>
    {
        var sub = await LoadOwnedAsync(client, http, id, ct);
        var plan = await _plans.RequireAsync(client, planHandle, ct);
        if (sub.Product?.Handle == plan.Handle)
            throw new MaxioProblem(409, "The subscription is already on that plan.");

        var migratable = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        try
        {
            SubscriptionResponse r;
            if (migratable)
            {
                r = await client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                    },
                }, NoRetry, ct);
            }
            else
            {
                // A cancelled (or otherwise non-migratable) subscription is put on the new plan directly;
                // it stays in its state until the shopper restarts it.
                r = await client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                    },
                }, cancellationToken: ct);
            }
            return Results.Ok(Summary(r.Subscription!));
        }
        catch (SdkConnectionException)
        {
            return await SettleAsync(client, id, s => s.Product?.Handle == plan.Handle, ct);
        }
    });

    // ---------------------------------------------------------------- 7. usage for a day
    public Task<IResult> UsageForDay(HttpContext http, int id, string? date) => _facade.RunAsync(http, async (client, ct) =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioProblem(400, "date must be given as YYYY-MM-DD.");
        await LoadOwnedAsync(client, http, id, ct);

        var components = await client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);

        var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
        var until = since.AddDays(1); // the day after the day wanted
        var truncated = false;
        var result = new List<ComponentUsageDto>();

        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var complete = false;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var usages = await client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // CreatedAt carries the site's offset, so .Date is the site-local day.
                    if (u.CreatedAt == null || u.CreatedAt.Value.Date != day.Date) continue;
                    var qty = QuantityOf(u);
                    total += qty ?? 0;
                    entries.Add(new UsageEntryDto(u.Id, qty?.ToString(CultureInfo.InvariantCulture), u.Memo, u.CreatedAt));
                }
                if (usages.Count < PER_PAGE) { complete = true; break; }
            }
            if (!complete) truncated = true;
            result.Add(new ComponentUsageDto(c!.ComponentId, c.Name, c.UnitName, total, entries));
        }
        return Results.Ok(new UsageForDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated));
    });

    private static decimal? QuantityOf(MaxioAdvancedBilling.Models.Usage u)
    {
        if (u.Quantity == null) return null;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ---------------------------------------------------------------- 8. new plans (staff)
    public Task<IResult> CreatePlan(HttpContext http, string? name, decimal? monthlyPrice, int? brandId) => _facade.RunAsync(http, async (client, ct) =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioProblem(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new MaxioProblem(400, "monthlyPrice must be positive with at most 2 decimals.");
        if (brandId == null) throw new MaxioProblem(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, ct);
        if (brand == null) throw new MaxioProblem(422, $"Brand {brandId} is not in the catalog.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new MaxioProblem(400, "name must contain letters or digits.");
        var familyHandle = SubscribablePlans.BRAND_FAMILY_PREFIX + brand.Id;

        await EnsureFamilyAsync(client, familyHandle, brand.Brand, ct);

        var claimKey = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(claimKey, handle, ct))
            throw new MaxioProblem(409, "A plan with this name is already being created.");
        try
        {
            try
            {
                var created = await client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, ct);
                return Results.Created($"api/admin/plans/{created.Product.Id}", SubscribablePlans.ToDto(created.Product));
            }
            catch (SdkConnectionException)
            {
                var found = await client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
                return Results.Created($"api/admin/plans/{found.Product.Id}", SubscribablePlans.ToDto(found.Product));
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    });

    private async Task EnsureFamilyAsync(MaxioAdvancedBillingClient client, string handle, string brandName, CancellationToken ct)
    {
        async Task<bool> ExistsAsync()
        {
            var families = await client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
            return families.Any(f => f.ProductFamily?.Handle == handle);
        }

        if (await ExistsAsync()) return;
        var claimKey = $"fam:{handle}";
        if (!await _claims.TryClaimAsync(claimKey, handle, ct))
        {
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500, ct);
                if (await ExistsAsync()) return;
            }
            throw new MaxioProblem(409, "The brand is being set up, try again shortly.");
        }
        try
        {
            try
            {
                await client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle },
                    },
                }, NoRetry, ct);
            }
            catch (SdkConnectionException)
            {
                if (!await ExistsAsync()) throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    // ---------------------------------------------------------------- 9. currency price (staff)
    public Task<IResult> AddCurrencyPrice(HttpContext http, int planId, string? currency, decimal? price) => _facade.RunAsync(http, async (client, ct) =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new MaxioProblem(400, "currency must be a 3-letter code.");
        currency = currency.Trim().ToUpperInvariant();
        // Maxio takes this price as an integer number of currency units, so fractions cannot be expressed.
        if (price == null || price <= 0 || decimal.Truncate(price.Value) != price)
            throw new MaxioProblem(400, "price must be a positive whole number of currency units.");

        var site = await client.Sites.ReadSite(cancellationToken: ct);
        var allowed = site.Site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new MaxioProblem(422, $"Currency {currency} is not enabled on the billing site (enabled: {string.Join(", ", allowed)}).");

        var product = (await client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product;
        var pricePoint = product.DefaultProductPricePointId
            ?? throw new MaxioProblem(422, "The plan has no default price point.");

        var claimKey = $"ccy:{planId}:{currency}";
        if (!await _claims.TryClaimAsync(claimKey, claimKey, ct))
            throw new MaxioProblem(409, "A price in this currency is already being added.");
        try
        {
            var created = await client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePoint,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                    {
                        new() { Currency = currency, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline },
                    },
                },
            }, NoRetry, ct);
            return Results.Created($"api/admin/plans/{planId}/currency-prices",
                created.CurrencyPrices.Select(p => new CurrencyPriceDto(p.Currency, p.Price, p.FormattedPrice, p.Role?.Value)).ToList());
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    });

    // ---------------------------------------------------------------- 10. next billing date (staff)
    public Task<IResult> SetNextBillingDate(HttpContext http, int id, DateOnly? date) => _facade.RunAsync(http, async (client, ct) =>
    {
        if (date == null) throw new MaxioProblem(400, "date is required (YYYY-MM-DD).");
        if (date.Value <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new MaxioProblem(400, "The next billing date must be in the future.");

        var sub = (await client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription!;
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new MaxioProblem(409, $"A subscription in state '{sub.State?.Value}' is not billed, so it has no next billing date to set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset
            ?? throw new MaxioProblem(409, "The subscription has no billing period to move.");

        // Noon in the site's time zone: a date alone would be read as a midnight in another zone.
        var when = new DateTimeOffset(date.Value.Year, date.Value.Month, date.Value.Day, 12, 0, 0, offset);
        await client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
        }, cancellationToken: ct);

        var after = (await client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription!;
        if (after.CurrentPeriodEndsAt == null || DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) != date.Value)
            throw new MaxioProblem(502, "The billing system did not apply the requested next billing date.");
        return Results.Ok(Summary(after));
    });

    // ---------------------------------------------------------------- helpers
    /// <summary>Reads a subscription and requires it to belong to the signed-in shopper (404 otherwise).</summary>
    private static async Task<Subscription> LoadOwnedAsync(MaxioAdvancedBillingClient client, HttpContext http, int id, CancellationToken ct)
    {
        var user = UserName(http) ?? throw new MaxioProblem(401, "Sign in first.");
        Subscription sub;
        try
        {
            sub = (await client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription!;
        }
        catch (ApiException<RawError> ex) when (MaxioFacade.IsNotFound(ex))
        {
            throw new MaxioProblem(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new MaxioProblem(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionSummaryDto Summary(Subscription s) =>
        new(s.Id, s.State?.Value, s.Product?.Handle, s.CurrentPeriodEndsAt);
}
