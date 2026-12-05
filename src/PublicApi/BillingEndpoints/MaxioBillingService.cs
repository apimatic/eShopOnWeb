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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>All Maxio-backed billing behaviour. Failures surface as <see cref="BillingException"/>.</summary>
public class MaxioBillingService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------- error translation ----------

    private async Task<T> Call<T>(Func<Task<T>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            string? detail = null;
            try { detail = Detail(ex); } catch (Exception de) { _logger.LogWarning(de, "Could not read the Maxio error body"); }
            _logger.LogWarning("Maxio {What} failed with HTTP {Status}", what, status);
            var reason = $"Maxio could not {what} (HTTP {status}){(string.IsNullOrWhiteSpace(detail) ? "" : ": " + Trim(detail))}.";
            throw status switch
            {
                404 => new BillingException(404, $"Maxio could not {what}: not found.", ex),
                401 or 403 => new BillingException(502, "Billing provider unavailable.", ex),
                429 => new BillingException(503, "Billing provider is busy; try again later.", ex),
                >= 400 and < 500 => new BillingException(status, reason, ex),
                _ => new BillingException(502, $"Billing provider failed to {what}.", ex)
            };
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio {What} failed without a usable answer", what);
            throw new BillingException(502, $"Billing provider did not answer while trying to {what}; the outcome is unknown.", ex);
        }
    }

    /// <summary>Reads Maxio's own reason out of the typed error body each operation declares.</summary>
    private static string? Detail(ApiException ex)
    {
        static string? Lst(bool ok, ErrorListResponse1? b) => ok && b != null ? string.Join("; ", b.Errors) : null;
        static string? Map(bool ok, ErrorArrayMapResponse1? b) => ok && b?.Errors != null ? System.Text.Json.JsonSerializer.Serialize(b.Errors) : null;
        switch (ex)
        {
            case ApiException<RawError> e: return e.Error.ReadAsString();
            case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b1), b1);
            case ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> e:
                return e.Error.TryGetCustomerErrorResponse1(out var c) && c != null ? System.Text.Json.JsonSerializer.Serialize(c) : null;
            case ApiException<MaxioAdvancedBilling.Errors.PauseSubscriptionError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b2), b2);
            case ApiException<MaxioAdvancedBilling.Errors.ResumeSubscriptionError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b3), b3);
            case ApiException<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b4), b4);
            case ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b5), b5);
            case ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b6), b6);
            case ApiException<MaxioAdvancedBilling.Errors.CreateProductError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b7), b7);
            case ApiException<MaxioAdvancedBilling.Errors.CreateProductFamilyError> e: return Lst(e.Error.TryGetErrorListResponse1(out var b8), b8);
            case ApiException<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError> e: return Map(e.Error.TryGetErrorArrayMapResponse1(out var m1), m1);
            case ApiException<MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError> e: return Map(e.Error.TryGetErrorArrayMapResponse1(out var m2), m2);
            default: return null;
        }
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    private static async Task<T?> OrNull<T>(Func<Task<T>> call) where T : class
    {
        try { return await call(); }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    // ---------- plans ----------

    public async Task<(List<Product> Products, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var current = page;
            var batch = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = current, PerPage = PER_PAGE }, cancellationToken: ct), "list plans");
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < PER_PAGE) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description,
        (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name);

    public async Task<ListPlansResponse> GetPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ListPlansAsync(ct);
        return new ListPlansResponse(products.Select(ToPlan).ToList(), truncated);
    }

    /// <summary>The plan list is the set of plans this app offers; a handle must be in it.</summary>
    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await ListPlansAsync(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan list is too long to verify the plan; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    // ---------- subscriptions ----------

    public async Task<SubscriptionDto> SubscribeAsync(string caller, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        await EnsureCustomerAsync(caller, ct);

        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct), "read the billing site");
        var collection = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        using var claim = _claims.Claim($"subscribe:{caller}:{plan.Handle}");
        var before = await ListCustomerSubscriptionIdsAsync(caller, ct);
        Subscription created;
        try
        {
            created = (await Call(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerReference = caller,
                    PaymentCollectionMethod = collection
                }
            }
        }, cancellationToken: ct), "create the subscription")).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 502 && ex.InnerException is SdkException)
        {
            // Outcome unknown: look for a subscription to this plan that did not exist before the call.
            var customer = await FindCustomerAsync(caller, ct);
            var found = customer?.Customer.Id == null ? null : (await Call(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Customer.Id.Value }, cancellationToken: ct), "list the customer subscriptions"))
                .Select(x => x.Subscription).FirstOrDefault(x => x.Id.HasValue && !before.Contains(x.Id.Value) && x.Product?.Handle == plan.Handle);
            if (found == null) throw;
            created = found;
        }
        _logger.LogInformation("Subscription {Id} created for {Caller} on plan {Plan}", created.Id, caller, plan.Handle);
        return await ToDtoAsync(created, ct);
    }

    private async Task<HashSet<int>> ListCustomerSubscriptionIdsAsync(string caller, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(caller, ct);
        if (customer?.Customer.Id == null) return new HashSet<int>();
        var list = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Customer.Id.Value }, cancellationToken: ct), "list the customer subscriptions");
        return list.Select(x => x.Subscription.Id).Where(i => i.HasValue).Select(i => i!.Value).ToHashSet();
    }

    private Task<CustomerResponse?> FindCustomerAsync(string caller, CancellationToken ct) =>
        OrNull(() => Call(() => _client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct), "look up the customer"));

    private async Task EnsureCustomerAsync(string caller, CancellationToken ct)
    {
        if (await FindCustomerAsync(caller, ct) != null) return;

        try
        {
            using var claim = _claims.Claim($"customer:{caller}");
            var at = caller.IndexOf('@');
            await Call(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = at > 0 ? caller[..at] : caller,
                        LastName = "-",
                        Email = caller.Contains('@') ? caller : caller + "@example.com",
                        Reference = caller
                    }
                }
            }, cancellationToken: ct), "create the customer");
        }
        catch (DuplicateException)
        {
            // A parallel request is creating the customer: wait briefly for it to appear.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(300, ct);
                if (await FindCustomerAsync(caller, ct) != null) return;
            }
            throw;
        }
        catch (BillingException ex) when (ex.StatusCode == 502)
        {
            // Outcome unknown: settle by re-reading before reporting.
            if (await FindCustomerAsync(caller, ct) == null) throw;
        }
    }

    private async Task<Subscription> OwnedAsync(string caller, int id, CancellationToken ct)
    {
        var sub = await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "read the subscription");
        if (!string.Equals(sub.Subscription.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub.Subscription;
    }

    /// <summary>
    /// Runs a write on an existing subscription. If the connection fails after Maxio may have acted (502),
    /// re-read the subscription and accept the write when it shows the wanted result.
    /// </summary>
    private async Task<Subscription> WriteAsync(int id, Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> done, CancellationToken ct)
    {
        try
        {
            return (await write()).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 502 && ex.InnerException is SdkException)
        {
            var again = (await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "read the subscription")).Subscription;
            if (done(again)) return again;
            throw;
        }
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        bool paid;
        if (s.BalanceInCents.HasValue)
        {
            paid = s.BalanceInCents.Value == 0;
        }
        else
        {
            decimal due = 0;
            var complete = false;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var current = page;
                var invoices = await Call(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = current, PerPage = PER_PAGE
                }, cancellationToken: ct), "list invoices");
                foreach (var inv in invoices.Invoices)
                    if (!string.IsNullOrWhiteSpace(inv.DueAmount))
                        due += decimal.Parse(inv.DueAmount, CultureInfo.InvariantCulture);
                if (invoices.Invoices.Count < PER_PAGE) { complete = true; break; }
            }
            if (!complete) throw new BillingException(502, "Could not determine the subscription balance.");
            paid = due == 0;
        }
        return new SubscriptionDto(s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, paid,
            s.BalanceInCents, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string caller, int id, CancellationToken ct)
        => await ToDtoAsync(await OwnedAsync(caller, id, ct), ct);

    public async Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct)
    {
        await OwnedAsync(caller, id, ct);
        var r = await WriteAsync(id, () => Call(() => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "pause the subscription"),
            x => x.State == SubscriptionState.OnHold, ct);
        return await ToDtoAsync(r, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct)
    {
        await OwnedAsync(caller, id, ct);
        var r = await WriteAsync(id, () => Call(() => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "resume the subscription"),
            x => x.State != SubscriptionState.OnHold, ct);
        return await ToDtoAsync(r, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct)
    {
        await OwnedAsync(caller, id, ct);
        var r = await WriteAsync(id, () => Call(() => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "cancel the subscription"),
            x => x.State == SubscriptionState.Canceled, ct);
        return await ToDtoAsync(r, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct)
    {
        await OwnedAsync(caller, id, ct);
        var r = await WriteAsync(id, () => Call(() => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct), "restart the subscription"),
            x => x.State != SubscriptionState.Canceled, ct);
        return await ToDtoAsync(r, ct);
    }

    public async Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var current = await OwnedAsync(caller, id, ct);

        Subscription after;
        if (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing)
        {
            after = await WriteAsync(id, () => Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                }
            }, cancellationToken: ct), "switch the plan"), x => x.Product?.Handle == plan.Handle, ct);
        }
        else
        {
            after = await WriteAsync(id, () => Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                }
            }, cancellationToken: ct), "switch the plan"), x => x.Product?.Handle == plan.Handle, ct);
        }

        // Confirm the caller is on the new plan.
        if (after.Product?.Handle != plan.Handle)
            after = (await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "read the subscription")).Subscription;
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(409, "The subscription is not on the requested plan after the switch.");
        return await ToDtoAsync(after, ct);
    }

    public async Task<DailyUsageResponse> GetUsageAsync(string caller, int id, string? date, CancellationToken ct)
    {
        var day = ParseDate(date, "date");
        await OwnedAsync(caller, id, ct);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct), "list subscription components");

        var result = new List<ComponentUsageDto>();
        foreach (var item in components)
        {
            var c = item.Component;
            if (c?.ComponentId == null || c.Kind != ComponentKind.MeteredComponent) continue;
            var componentId = c.ComponentId.Value;
            var usages = new List<UsageRecordDto>();
            var truncated = true;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var current = page;
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = current,
                    PerPage = PER_PAGE
                }, cancellationToken: ct), "list usage");
                usages.AddRange(batch.Select(b => b.Usage).Select(u => new UsageRecordDto(
                    u.Id, u.Memo,
                    u.Quantity == null ? null : u.Quantity.Match<string?>(s => s, i => i.ToString(CultureInfo.InvariantCulture), _ => null),
                    u.CreatedAt)));
                if (batch.Count < PER_PAGE) { truncated = false; break; }
            }
            result.Add(new ComponentUsageDto(c.ComponentId, c.ComponentHandle, c.Name, usages, truncated));
        }
        return new DailyUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    // ---------- staff ----------

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? price, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null or <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "monthlyPrice must be positive with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var catalogBrand = (await _brands.ListAsync(ct)).FirstOrDefault(b => string.Equals(b.Brand, brand, StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null) throw new BillingException(400, $"Brand '{brand}' is not in the catalog.");

        var familyHandle = "brand-" + Slug(catalogBrand.Brand);
        await EnsureFamilyAsync(catalogBrand, familyHandle, ct);
        var handle = Slug(name);

        using var claim = _claims.Claim($"plan:{handle}");
        ProductResponse created;
        try
        {
            created = await Call(() => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = name.Trim(),
                        PriceInCents = (long)(price.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, cancellationToken: ct), "create the plan");
        }
        catch (BillingException ex) when (ex.StatusCode == 502)
        {
            // Outcome unknown: settle by re-reading with the handle.
            var settled = await OrNull(() => Call(() => _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct), "look up the plan"));
            if (settled == null) throw;
            created = settled;
        }
        return ToPlan(created.Product);
    }

    private async Task EnsureFamilyAsync(CatalogBrand brand, string handle, CancellationToken ct)
    {
        async Task<bool> Exists()
        {
            var list = await Call(() => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct), "list product families");
            return list.Any(f => f.ProductFamily?.Handle == handle);
        }
        if (await Exists()) return;
        try
        {
            using var claim = _claims.Claim($"family:{brand.Id}");
            await Call(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                }
            }, cancellationToken: ct), "create the plan brand");
        }
        catch (BillingException ex) when (ex.StatusCode == 502)
        {
            if (!await Exists()) throw;
        }
        catch (DuplicateException)
        {
            for (var i = 0; i < 10 && !await Exists(); i++) await Task.Delay(300, ct);
        }
    }

    public async Task<object> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a 3-letter code.");
        if (price is null or <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "price must be positive with at most 2 decimals.");
        var code = currency.Trim().ToUpperInvariant();

        var plan = (await Call(() => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: ct), "read the plan")).Product;
        if (plan.DefaultProductPricePointId == null) throw new BillingException(409, "The plan has no default price point.");
        var pricePointId = plan.DefaultProductPricePointId.Value;

        async Task<CurrencyPrice?> ReadPrice()
        {
            var pp = (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: ct), "read the plan price point")).PricePoint;
            return pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        }

        var current = await ReadPrice();
        var whole = decimal.Truncate(price.Value);

        using var claim = _claims.Claim($"currency:{planId}:{code}");
        try
        {
            if (current?.Id == null)
            {
                await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = code, Price = (int)whole, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: ct), "add the currency price");
                current = await ReadPrice();
            }
            if (current?.Id != null && (current.Price == null || (decimal)current.Price.Value != price.Value))
            {
                var priceId = current.Id.Value;
                await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = priceId, Price = (double)price.Value } }
                    }
                }, cancellationToken: ct), "update the currency price");
            }
        }
        catch (BillingException ex) when (ex.StatusCode == 502)
        {
            var settled = await ReadPrice();
            if (settled?.Price == null || (decimal)settled.Price.Value != price.Value) throw;
        }

        var final = await ReadPrice();
        return new { PlanId = planId, Currency = code, Price = final?.Price };
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        var day = ParseDate(date, "date");
        var at = new DateTimeOffset(day.AddHours(12), TimeSpan.Zero);
        await WriteAsync(id, () => Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
        }, cancellationToken: ct), "set the next billing date"),
            x => x.CurrentPeriodEndsAt?.UtcDateTime.Date == day.Date, ct);
        var read = (await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "read the subscription")).Subscription;
        if (read.CurrentPeriodEndsAt == null || read.CurrentPeriodEndsAt.Value.UtcDateTime.Date != day.Date)
            throw new BillingException(409, "Maxio did not apply the requested next billing date.");
        return await ToDtoAsync(read, ct);
    }

    // ---------- helpers ----------

    private static DateTime ParseDate(string? date, string field)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new BillingException(400, $"{field} must be a date formatted yyyy-MM-dd.");
        return d.Date;
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        var slug = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug;
    }
}
