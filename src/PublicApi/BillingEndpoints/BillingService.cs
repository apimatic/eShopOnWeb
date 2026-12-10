using System;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every failure leaves this class as a
/// <see cref="BillingException"/> carrying the HTTP status the endpoint answers with.
/// </summary>
public class BillingService
{
    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int PageSize = 200;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlansAsync(ct);
        return new ListPlansResponse(plans, truncated);
    }

    /// <summary>Offered plans: live products inside a brand family this application created.</summary>
    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var families = await Read(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var f in families.Select(x => x.ProductFamily).Where(f => f?.Id is not null && f.ArchivedAt is null
                     && (f.Handle ?? "").StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)))
        {
            int? brandId = int.TryParse(f!.Handle![BrandFamilyPrefix.Length..], out var b) ? b : null;
            var page = 1;
            for (; ; page++)
            {
                if (page > 20) { truncated = true; break; }
                var products = await Read(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new Req.ProductFamilies.ListProductsForProductFamilyRequest { ProductFamilyId = f.Id!.Value.ToString(CultureInfo.InvariantCulture), Page = page, PerPage = PageSize }, cancellationToken: ct));
                if (products.Count == 0) break;
                foreach (var p in products.Select(x => x.Product).Where(p => p.ArchivedAt is null && p.Handle is not null))
                    plans.Add(ToPlan(p, brandId, f.Name));
            }
        }
        return (plans, truncated);
    }

    private static PlanDto ToPlan(Product p, int? brandId, string? brand) =>
        new(p.Id ?? 0, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, brandId, brand);

    /// <summary>The handle must be a plan the plan list offers; a product that merely exists is not enough.</summary>
    private async Task<PlanDto> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            if (truncated) throw new BillingException(503, "The plan catalogue could not be read completely; try again later.");
            throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
        }
        return plan;
    }

    // ---------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedAsync(planHandle, ct);
        var reference = user.ToLowerInvariant();

        await using var claim = await ClaimAsync($"subscribe:{reference}:{plan.Handle}", "a subscription request for this plan is already in progress");

        var customerReference = await EnsureCustomerAsync(user, ct);
        var site = await Read(() => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var subscriptionReference = Guid.NewGuid().ToString("N");

        var created = await Write(
            () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerReference = customerReference,
                        PaymentCollectionMethod = method,
                        Reference = subscriptionReference,
                    },
                },
            }, cancellationToken: ct),
            async () =>
            {
                try { return await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = subscriptionReference }, cancellationToken: ct); }
                catch (ApiException<FindSubscriptionError> ex) when ((int)ex.StatusCode == 404) { return null; }
            },
            validation: 422);
        return await ToDtoAsync(created.Subscription!, ct);
    }

    private async Task<string> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var reference = user.ToLowerInvariant();
        if (await FindCustomerAsync(reference, ct) is not null) return reference;

        var account = await _users.FindByNameAsync(user);
        var email = account?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Your account has no e-mail address, which billing requires.");

        await using var claim = await ClaimAsync($"customer:{reference}", "your billing profile is being created; try again");
        await Write(
            () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = email.Split('@')[0],
                        LastName = "Shopper",
                        Email = email,
                        Reference = reference,
                    },
                },
            }, cancellationToken: ct),
            async () => await FindCustomerAsync(reference, ct) is { } c ? new CustomerResponse { Customer = c } : null,
            validation: 422);
        return reference;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException) { throw Translate(ex, 422); }
    }

    /// <summary>Reads a subscription and refuses with the same 404 when it is missing or someone else's.</summary>
    private async Task<Subscription> OwnedAsync(string user, int id, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct)
                  ?? throw new BillingException(404, "Subscription not found.");
        if (!string.Equals(sub.Customer?.Reference, user.ToLowerInvariant(), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException) { throw Translate(ex, 422); }
    }

    public async Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        await ToDtoAsync(await OwnedAsync(user, id, ct), ct);

    /// <summary>paid = the shopper owes nothing: no balance and no invoice still due. Not derived from the state.</summary>
    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var paid = (s.BalanceInCents ?? 0) <= 0 && !await HasDueInvoiceAsync(s.Id!.Value, ct);
        return new SubscriptionDto(s.Id!.Value, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, paid,
            s.BalanceInCents ?? 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private async Task<bool> HasDueInvoiceAsync(int subscriptionId, CancellationToken ct)
    {
        for (var page = 1; page <= 10; page++)
        {
            var r = await Read(() => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest { SubscriptionId = subscriptionId, Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
            {
                var st = inv.Status;
                if (st == InvoiceStatus.Draft || st == InvoiceStatus.Paid || st == InvoiceStatus.Voided || st == InvoiceStatus.Canceled) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return true;
            }
            if (r.Invoices.Count < PageSize) return false;
        }
        throw new BillingException(502, "Could not determine whether the subscription is paid.");
    }

    public async Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct)
    {
        await OwnedAsync(user, id, ct);
        await using var claim = await ClaimAsync($"pause:{id}", "a pause is already in progress");
        var r = await Write(() => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            () => ReconcileAsync(id, s => s.State == SubscriptionState.OnHold, ct), validation: 409);
        return await ToDtoAsync(r.Subscription!, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, "Only a paused subscription can be resumed.");
        await using var claim = await ClaimAsync($"resume:{id}", "a resume is already in progress");
        var r = await Write(() => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            () => ReconcileAsync(id, s => s.State != SubscriptionState.OnHold, ct), validation: 409);
        return await ToDtoAsync(r.Subscription!, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(user, id, ct);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already canceled.");
        await using var claim = await ClaimAsync($"cancel:{id}", "a cancellation is already in progress");
        var r = await Write(() => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            () => ReconcileAsync(id, s => s.State == SubscriptionState.Canceled, ct), validation: 409);
        return await ToDtoAsync(r.Subscription!, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, "Only a canceled subscription can be restarted.");
        await using var claim = await ClaimAsync($"restart:{id}", "a restart is already in progress");
        var r = await Write(() => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, ct),
            () => ReconcileAsync(id, s => s.State != SubscriptionState.Canceled, ct), validation: 409);
        return await ToDtoAsync(r.Subscription!, ct);
    }

    /// <summary>Switches at any time: active/trialing subscriptions migrate, any other state (cancelled included) is updated in place.</summary>
    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await OwnedAsync(user, id, ct);
        var plan = await RequireOfferedAsync(planHandle, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        await using var claim = await ClaimAsync($"switch:{id}", "a plan change is already in progress");
        Task<SubscriptionResponse?> Reconcile() => ReconcileAsync(id, s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase), ct);

        SubscriptionResponse r;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            r = await Write(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } },
            }, cancellationToken: ct), Reconcile, validation: 422);
        }
        else
        {
            r = await Write(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, NoRetry, ct), Reconcile, validation: 422);
        }
        return await ToDtoAsync(r.Subscription!, ct);
    }

    /// <summary>Re-reads a subscription after a write whose outcome is unknown; null when the write did not land.</summary>
    private async Task<SubscriptionResponse?> ReconcileAsync(int id, Func<Subscription, bool> landed, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        return s is not null && landed(s) ? new SubscriptionResponse { Subscription = s } : null;
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDayResponse> UsageAsync(string user, int id, DateOnly day, CancellationToken ct)
    {
        await OwnedAsync(user, id, ct);
        var components = await Read(() => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId is not null
                     && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
        {
            var entries = new List<UsageEntryDto>();
            long total = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > 25) { truncated = true; break; }
                var usages = await Read(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = since.AddDays(1),
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // until_date is inclusive of the next midnight; only usage recorded on the picked (site-local) day counts.
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    string? q = null;
                    if (u.Quantity is { } qty)
                    {
                        if (qty.TryGetInt(out var qi)) { q = qi.ToString(CultureInfo.InvariantCulture); total += qi; }
                        else if (qty.TryGetString(out var qs)) { q = qs; if (long.TryParse(qs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ql)) total += ql; }
                    }
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (usages.Count < PageSize) break;
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, truncated, entries));
        }
        return new UsageDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), anyTruncated, result);
    }

    // ------------------------------------------------------------ staff: plans

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is not > 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        if (request.BrandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(request.BrandId.Value, ct)
                    ?? throw new BillingException(422, $"Brand {request.BrandId} is not in the shop's catalog.");

        var slug = Slug(request.Name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var familyHandle = $"{BrandFamilyPrefix}{brand.Id}";
        var handle = $"b{brand.Id}-{slug}";

        await using var claim = await ClaimAsync($"plan:{brand.Id}:{slug}", "that plan is already being created");
        var familyId = await EnsureFamilyAsync(familyHandle, brand.Brand, ct);
        var price = (long)decimal.Round(request.MonthlyPrice.Value * 100m);

        var created = await Write(() => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
        {
            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = request.Name.Trim(),
                    Description = request.Name.Trim(),
                    Handle = handle,
                    PriceInCents = price,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    RequireCreditCard = false,
                },
            },
        }, cancellationToken: ct), async () =>
        {
            try { return await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        }, validation: 409);
        return ToPlan(created.Product, brand.Id, brand.Brand);
    }

    private async Task<int> EnsureFamilyAsync(string handle, string name, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await Read(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt is null)?.Id;
        }
        if (await Find() is { } existing) return existing;

        await using var claim = await ClaimAsync($"family:{handle}", "the brand's plan family is being created; try again");
        var created = await Write(() => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
        {
            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } },
        }, cancellationToken: ct), async () => await Find() is { } id ? new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Handle = handle } } : null, validation: 409);
        return created.ProductFamily!.Id!.Value;
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
        if (request.Price is not > 0) throw new BillingException(400, "price must be greater than zero.");
        var currency = request.Currency.Trim().ToUpperInvariant();

        Product product;
        try { product = (await _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "Plan not found."); }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException) { throw Translate(ex, 422); }
        if (product.ArchivedAt is not null || !(product.ProductFamily?.Handle ?? "").StartsWith(BrandFamilyPrefix, StringComparison.Ordinal))
            throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no price point.");

        var site = await Read(() => _client.Sites.ReadSite(cancellationToken: ct));
        if (!(site.Site.NonPrimaryCurrencies ?? []).Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"Currency {currency} is not configured for the billing site (or is its primary currency).");

        await using var claim = await ClaimAsync($"currency:{planId}:{currency}", "that currency price is already being created");
        var r = await Write(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
        {
            ProductPricePointId = pricePointId,
            Body = new CreateProductCurrencyPricesRequest
            {
                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = ToPriceUnits(request.Price.Value), Role = CurrencyPriceRole.Baseline }],
            },
        }, cancellationToken: ct), async () =>
        {
            var pp = await _client.ProductPricePoints.ListProductPricePoints(new Req.ProductPricePoints.ListProductPricePointsRequest { ProductId = planId, CurrencyPrices = true }, cancellationToken: ct);
            var found = pp.PricePoints.FirstOrDefault(p => p.Id == pricePointId)?.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
            return found is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
        }, validation: 409);
        var row = r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto(row?.Currency ?? currency, row?.Price, row?.FormattedPrice);
    }

    // Maxio's int price: whole units of the currency (verified against the sandbox: see FormattedPrice in the answer).
    private static int ToPriceUnits(decimal price)
    {
        if (decimal.Round(price) != price)
            throw new BillingException(422, "Currency prices must be whole amounts.");
        return checked((int)price);
    }

    // ----------------------------------------------------- staff: next billing

    public async Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct) ?? throw new BillingException(404, "Subscription not found.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date < today) throw new BillingException(422, "The next billing date cannot be in the past.");
        var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, offset);

        await using var claim = await ClaimAsync($"billdate:{id}", "a billing date change is already in progress");
        bool Landed(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } d && DateOnly.FromDateTime(d.DateTime) == date;
        var r = await Write(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct),
            () => ReconcileAsync(id, Landed, ct), validation: 422);

        var after = await ReadSubscriptionAsync(id, ct) ?? r.Subscription!;
        if (!Landed(after))
            throw new BillingException(502, $"Maxio accepted the change but the subscription's next billing is {(after.NextAssessmentAt ?? after.CurrentPeriodEndsAt)?.ToString("O")}, not {date:yyyy-MM-dd}.");
        var willBill = after.State is { } st && st != SubscriptionState.OnHold && st != SubscriptionState.Canceled && st != SubscriptionState.Expired;
        return new NextBillingDateResponse(await ToDtoAsync(after, ct), date, willBill);
    }

    // ---------------------------------------------------------------- plumbing

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<T> Read<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException) { throw Translate(ex, 422); }
    }

    /// <summary>
    /// A write: when the connection fails after Maxio may have acted, the outcome is settled by re-reading
    /// (reconcile returns null when the write did not land).
    /// </summary>
    private async Task<T> Write<T>(Func<Task<T>> call, Func<Task<T?>> reconcile, int validation) where T : class
    {
        try { return await call(); }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is ResponseDeserializationException rd && (int)rd.StatusCode is >= 200 and < 300))
        {
            _logger.LogError(ex, "Maxio write outcome unknown; reconciling");
            try
            {
                if (await reconcile() is { } settled) return settled;
            }
            catch (Exception inner) when (inner is not OperationCanceledException)
            {
                throw new BillingException(502, "The billing system did not confirm the change; its outcome is unknown. Check the subscription before retrying.", inner);
            }
            throw new BillingException(502, "The billing system did not apply the change; it is safe to try again.", ex);
        }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException) { throw Translate(ex, validation); }
    }

    /// <summary>The one place Maxio/SDK failures become a status and a caller-safe reason.</summary>
    private BillingException Translate(Exception ex, int validationStatus)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Describe(api);
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, api.Method, api.RequestUri, detail);
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                    return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
                return status switch
                {
                    404 => new BillingException(404, "Not found at the billing system.", ex),
                    409 or 422 => new BillingException(validationStatus, detail, ex),
                    400 => new BillingException(422, detail, ex),
                    401 or 403 or 429 => new BillingException(502, "The billing system is unavailable.", ex),
                    _ => new BillingException(502, "The billing system could not process the request.", ex),
                };
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                return new BillingException(502, "The billing system is unavailable.", ex);
            default:
                return new BillingException(502, "Unexpected billing failure.", ex);
        }
    }

    private static string Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> e => Trim(e.Error.ReadAsString()),
        ApiException<UpdateSubscriptionError> e => Errors(e.Error),
        ApiException<CreateSubscriptionError> e => Errors(e.Error),
        ApiException<MigrateSubscriptionProductError> e => Errors(e.Error),
        ApiException<PauseSubscriptionError> e => Errors(e.Error),
        ApiException<ResumeSubscriptionError> e => Errors(e.Error),
        ApiException<ReactivateSubscriptionError> e => Errors(e.Error),
        ApiException<CreateProductError> e => Errors(e.Error),
        ApiException<CreateProductFamilyError> e => Errors(e.Error),
        _ => "The billing system refused the request.",
    };

    private static string Errors(ApiError error) => error switch
    {
        UpdateSubscriptionError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        CreateSubscriptionError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        MigrateSubscriptionProductError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        PauseSubscriptionError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        ResumeSubscriptionError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        ReactivateSubscriptionError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        CreateProductError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        CreateProductFamilyError e => e.Match(b => string.Join(" ", b.Errors), r => Trim(r.ReadAsString())),
        _ => "The billing system refused the request.",
    };

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    // ------------------------------------------------------------------ claims

    /// <summary>Claim -> SDK call -> release. The primary key refuses a second concurrent claim.</summary>
    private async Task<ClaimHandle> ClaimAsync(string key, string conflictMessage)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var row = new BillingClaim(key, DateTimeOffset.UtcNow);
            _db.BillingClaims.Add(row);
            try
            {
                await _db.SaveChangesAsync();
                return new ClaimHandle(_db, row);
            }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;
                if (attempt == 0)
                {
                    // A holder that died leaves a stale row; remove it once and try again (the key still arbitrates).
                    var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
                    if (existing is not null && DateTimeOffset.UtcNow - existing.CreatedAt > StaleClaim)
                    {
                        try
                        {
                            _db.BillingClaims.Remove(existing);
                            await _db.SaveChangesAsync();
                        }
                        catch (DbUpdateException) { }
                        _db.ChangeTracker.Clear();
                        continue;
                    }
                }
                throw new BillingException(409, conflictMessage);
            }
        }
        throw new BillingException(409, conflictMessage);
    }

    private sealed class ClaimHandle : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly BillingClaim _row;
        public ClaimHandle(CatalogContext db, BillingClaim row) { _db = db; _row = row; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_db.Entry(_row).State == EntityState.Detached) _db.BillingClaims.Attach(_row);
                _db.BillingClaims.Remove(_row);
                await _db.SaveChangesAsync();
            }
            catch (Exception) { /* a stale claim expires on its own */ }
        }
    }
}
