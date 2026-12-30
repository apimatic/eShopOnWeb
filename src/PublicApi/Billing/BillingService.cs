using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioProduct = MaxioAdvancedBilling.Models.Product;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit, string? Brand);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string State, long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, bool? Paid);

public record UsageEntryDto(long? Id, string Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? Unit, decimal TotalQuantity,
    bool Truncated, IReadOnlyList<UsageEntryDto> Usages);

public record UsageDto(int SubscriptionId, string Date, bool Complete, IReadOnlyList<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDto(int SubscriptionId, DateTimeOffset? NextBillingAt, string State);

/// <summary>Subscription billing on top of Maxio (the system of record).</summary>
public class BillingService
{
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    private static readonly Regex DateShape = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _maxio;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioCaller maxio, Converge converge,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _maxio = maxio;
        _converge = converge;
        _brands = brands;
        _logger = logger;
    }

    // ---- helpers --------------------------------------------------------------------------------

    /// <summary>One 90 s budget for everything a request does. Writes ignore the caller hanging up.</summary>
    public static CancellationTokenSource Bounded(CancellationToken requestAborted, bool write)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    public static string CallerRef(string? name)
    {
        var r = name?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(r)) throw new BillingException(401, "Sign in to use subscriptions.");
        return r;
    }

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static bool Running(MaxioSubscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static string StateText(MaxioSubscription s) => s.State?.Value ?? "unknown";

    private static SubscriptionDto Dto(MaxioSubscription s, bool? paid = null) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, StateText(s), s.BalanceInCents, s.CurrentPeriodEndsAt, paid);

    private static PlanDto PlanOf(MaxioProduct p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, p.PriceInCents ?? 0, (p.PriceInCents ?? 0) / 100m,
            p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    // ---- plans ----------------------------------------------------------------------------------

    private async Task<(List<MaxioProduct> Products, bool Truncated)> AllProducts(CancellationToken ct)
    {
        var all = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _maxio.Run("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct), ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null)!);
            if (batch.Count < 200) return (all, false);
        }
        return (all, true);
    }

    public async Task<PlanList> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await AllProducts(ct);
        return new PlanList(products.Where(p => p.ArchivedAt == null).Select(PlanOf).ToList(), truncated);
    }

    /// <summary>The plan handle must be one this app offers (a listed, non-archived product).</summary>
    private async Task<MaxioProduct> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await AllProducts(ct);
        var found = products.FirstOrDefault(p => p.ArchivedAt == null && p.Handle == handle);
        if (found != null) return found;
        if (truncated) throw new BillingException(503, "The plan list is too long to verify; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not available.");
    }

    // ---- customers & ownership --------------------------------------------------------------------

    private async Task<Customer?> FindCustomer(string callerRef, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Run("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = callerRef }, cancellationToken: ct), ct);
            return r.Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(string callerRef, CancellationToken ct) =>
        _converge.Once("customer:" + callerRef, c => FindCustomer(callerRef, c), async c =>
        {
            if (!callerRef.Contains('@')) throw new BillingException(400, "Your account has no e-mail address; cannot create billing profile.");
            var local = callerRef[..callerRef.IndexOf('@')];
            var r = await _maxio.Run("CreateCustomer", () => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = callerRef,
                            Reference = callerRef
                        }
                    }
                }, cancellationToken: c), c);
            return r.Customer!;
        }, ct);

    /// <summary>Reads the subscription and requires that it belongs to the caller; otherwise it is "not found".</summary>
    private async Task<MaxioSubscription> Owned(int id, string callerRef, CancellationToken ct)
    {
        var s = await ReadSub(id, ct);
        if (!string.Equals(s.Customer?.Reference, callerRef, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<MaxioSubscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await _maxio.Run("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), ct);
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    // ---- subscribe --------------------------------------------------------------------------------

    private static bool Live(MaxioSubscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    public async Task<(SubscriptionDto Subscription, bool Created)> Subscribe(string callerRef, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlan(planHandle, ct);
        var created = false;
        var sub = await _converge.Once($"sub:{callerRef}:{plan.Handle}",
            async c =>
            {
                var customer = await FindCustomer(callerRef, c);
                if (customer?.Id is not int cid) return null;
                var list = await _maxio.Run("ListCustomerSubscriptions", () => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = cid }, cancellationToken: c), c);
                return list.Select(x => x.Subscription).FirstOrDefault(s => s != null && Live(s) && s.Product?.Handle == plan.Handle);
            },
            async c =>
            {
                var customer = await EnsureCustomer(callerRef, c);
                var site = (await _maxio.Run("ReadSite", () => _client.Sites.ReadSite(cancellationToken: c), c)).Site;
                // No card: a collection method that does not need a payment profile.
                var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                var r = await _maxio.Run("CreateSubscription", () => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                PaymentCollectionMethod = method
                            }
                        }
                    }, cancellationToken: c), c);
                created = true;
                return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            }, ct);
        return (Dto(sub), created);
    }

    // ---- read -------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> GetSubscription(string callerRef, int id, CancellationToken ct)
    {
        var s = await Owned(id, callerRef, ct);
        return Dto(s, await IsPaid(s, ct));
    }

    private async Task<bool> IsPaid(MaxioSubscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is > 0) return false;
        var id = s.Id ?? 0;
        for (var page = 1; page <= 20; page++)
        {
            var r = await _maxio.Run("ListInvoices", () => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = 200 },
                cancellationToken: ct), ct);
            var invoices = r.Invoices ?? [];
            if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0))
                return false;
            if (invoices.Count < 200) break;
        }
        return true;
    }

    // ---- state changes ----------------------------------------------------------------------------

    private async Task<SubscriptionDto> Reload(int id, CancellationToken ct) => Dto(await ReadSub(id, ct));

    private BillingException Conflict(MaxioSubscription s, string what) =>
        new(409, $"Cannot {what} a subscription that is {StateText(s)}.");

    public async Task<SubscriptionDto> Pause(string callerRef, int id, CancellationToken ct)
    {
        var s = await Owned(id, callerRef, ct);
        if (s.State == SubscriptionState.OnHold) return Dto(s);
        if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.Pending
            || s.State == SubscriptionState.AwaitingSignup || s.State == SubscriptionState.FailedToCreate)
            throw Conflict(s, "pause");
        return await Settled(id, SubscriptionState.OnHold, null, async c => (await _maxio.Run("PauseSubscription",
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id },
                cancellationToken: c), c)).Subscription, ct);
    }

    public async Task<SubscriptionDto> Resume(string callerRef, int id, CancellationToken ct)
    {
        var s = await Owned(id, callerRef, ct);
        if (Running(s)) return Dto(s);
        if (s.State != SubscriptionState.OnHold) throw Conflict(s, "resume");
        return await Settled(id, null, Running, async c => (await _maxio.Run("ResumeSubscription",
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id },
                cancellationToken: c), c)).Subscription, ct);
    }

    public async Task<SubscriptionDto> Cancel(string callerRef, int id, CancellationToken ct)
    {
        var s = await Owned(id, callerRef, ct);
        if (s.State == SubscriptionState.Canceled) return Dto(s);
        if (s.State == SubscriptionState.Expired) throw Conflict(s, "cancel");
        return await Settled(id, SubscriptionState.Canceled, null, async c => (await _maxio.Run("CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id },
                cancellationToken: c), c)).Subscription, ct);
    }

    public async Task<SubscriptionDto> Restart(string callerRef, int id, CancellationToken ct)
    {
        var s = await Owned(id, callerRef, ct);
        if (Running(s)) return Dto(s);
        if (!(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid
              || s.State == SubscriptionState.TrialEnded || s.State == SubscriptionState.Expired))
            throw Conflict(s, "restart");
        return await Settled(id, null, Running, c => Reactivate(id, c), ct);
    }

    private async Task<MaxioSubscription?> Reactivate(int id, CancellationToken c) =>
        (await _maxio.Run("ReactivateSubscription", () => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
            }, cancellationToken: c), c)).Subscription;

    /// <summary>
    /// Runs a state-changing write on its own budget (never cut by the caller hanging up) and answers with
    /// what the provider holds: a dropped or refused write is settled by re-reading the subscription.
    /// </summary>
    private async Task<SubscriptionDto> Settled(int id, SubscriptionState? target, Func<MaxioSubscription, bool>? reached,
        Func<CancellationToken, Task<MaxioSubscription?>> write, CancellationToken _)
    {
        using var cts = Bounded(CancellationToken.None, write: true);
        var c = cts.Token;
        bool Done(MaxioSubscription s) => reached != null ? reached(s) : s.State == target;
        try
        {
            var s = await write(c);
            if (s != null && Done(s)) return Dto(s);
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504 or 409)
        {
            var now = await ReadSub(id, c);
            if (Done(now)) return Dto(now);
            throw;
        }
        var after = await ReadSub(id, c);
        return Dto(after);
    }

    // ---- switch -----------------------------------------------------------------------------------

    public async Task<SubscriptionDto> Switch(string callerRef, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlan(planHandle, ct);
        var s = await Owned(id, callerRef, ct);
        if (s.Product?.Handle == plan.Handle) return Dto(s);

        using var cts = Bounded(CancellationToken.None, write: true);
        var c = cts.Token;
        var handle = plan.Handle!;
        try
        {
            if (Running(s))
            {
                await Migrate(id, handle, c);
            }
            else if (s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Pending
                     || s.State == SubscriptionState.AwaitingSignup)
            {
                await ChangeProduct(id, handle, c);
            }
            else
            {
                // Canceled / unpaid / expired / trial ended / dunning states: change the product on the subscription
                // itself; if Maxio refuses that, bring the subscription back and migrate it.
                try
                {
                    await ChangeProduct(id, handle, c);
                }
                catch (BillingException ex) when (ex.StatusCode == 422)
                {
                    _logger.LogWarning("Product change on {State} subscription {Id} refused ({Reason}); reactivating then migrating",
                        StateText(s), id, ex.Message);
                    await Reactivate(id, c);
                    await Migrate(id, handle, c);
                }
            }
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504)
        {
            var now = await ReadSub(id, c);
            if (now.Product?.Handle != plan.Handle) throw;
            return Dto(now);
        }

        var after = await ReadSub(id, c);
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(502, "The billing system did not put the subscription on the new plan.");
        return Dto(after);
    }

    private Task Migrate(int id, string handle, CancellationToken c) =>
        _maxio.Run("MigrateSubscriptionProduct", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle }
                }
            }, cancellationToken: c), c);

    private Task ChangeProduct(int id, string handle, CancellationToken c) =>
        _maxio.Run("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, cancellationToken: c), c);

    // ---- usage ------------------------------------------------------------------------------------

    public async Task<UsageDto> Usage(string callerRef, int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateShape.IsMatch(date)
            || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        await Owned(id, callerRef, ct);

        var comps = await _maxio.Run("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct), ct);
        var metered = comps.Select(x => x.Component)
            .Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt == null && x.ComponentId != null)
            .ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var complete = true;
        var result = new List<ComponentUsageDto>();
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await _maxio.Run("ListUsages", () => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200
                    }, cancellationToken: ct), ct);
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    // until_date midnight is inclusive: keep only the picked calendar day.
                    if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityText(u), u.Memo, u.CreatedAt));
                }
                if (batch.Count < 200) { truncated = false; break; }
            }
            if (truncated) complete = false;
            result.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName,
                entries.Sum(e => decimal.TryParse(e.Quantity, NumberStyles.Number, CultureInfo.InvariantCulture, out var q) ? q : 0m),
                truncated, entries));
        }
        return new UsageDto(id, date, complete, result);
    }

    private static string QuantityText(Usage u)
    {
        if (u.Quantity is null) return "0";
        if (u.Quantity.TryGetString(out var s)) return s;
        if (u.Quantity.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return "0";
    }

    // ---- staff: plans -----------------------------------------------------------------------------

    public async Task<(PlanDto Plan, bool Created)> CreatePlan(string? name, decimal? monthlyPrice, string? brand, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null or <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than 0 with at most 2 decimals.");
        var handle = "plan-" + Slug(name);
        if (handle == "plan-") throw new BillingException(400, "name must contain letters or digits.");

        var brands = await _brands.ListAsync(ct);
        var match = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : string.IsNullOrWhiteSpace(brand) ? null
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null) throw new BillingException(400, "brand must be one of the brands in the shop's catalog.");

        var cents = (long)(monthlyPrice.Value * 100m);
        var familyHandle = "brand-" + match.Id;

        using var cts = Bounded(CancellationToken.None, write: true);
        var c = cts.Token;

        var family = await _converge.Once("family:" + familyHandle,
            async f => (await _maxio.Run("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: f), f)).Select(x => x.ProductFamily)
                .FirstOrDefault(x => x != null && x.Handle == familyHandle),
            async f => (await _maxio.Run("CreateProductFamily", () => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = match.Brand, Handle = familyHandle }
                    }
                }, cancellationToken: f), f)).ProductFamily!, c);

        var created = false;
        var product = await _converge.Once("product:" + handle,
            async f =>
            {
                MaxioProduct? existing;
                try
                {
                    existing = (await _maxio.Run("ReadProductByHandle", () => _client.Products.ReadProductByHandle(
                        new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: f), f)).Product;
                }
                catch (BillingException ex) when (ex.StatusCode == 404)
                {
                    return null;
                }
                if (existing == null) return null;
                if (existing.PriceInCents != cents || existing.ProductFamily?.Id != family.Id)
                    throw new BillingException(409, $"A plan '{handle}' already exists with a different price or brand.");
                return existing;
            },
            async f =>
            {
                var r = await _maxio.Run("CreateProduct", () => _client.Products.CreateProduct(
                    new CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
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
                    }, cancellationToken: f), f);
                created = true;
                return r.Product!;
            }, c);
        return (PlanOf(product) with { Brand = match.Brand }, created);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        var code = currency?.Trim().ToUpperInvariant();
        if (code is null || !Regex.IsMatch(code, "^[A-Z]{3}$")) throw new BillingException(400, "currency must be a 3-letter ISO code.");
        if (price is null or <= 0) throw new BillingException(400, "price must be greater than 0.");

        using var cts = Bounded(CancellationToken.None, write: true);
        var c = cts.Token;

        var product = (await _maxio.Run("ReadProduct", () => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: c), c)).Product
            ?? throw new BillingException(404, "Plan not found.");
        var site = (await _maxio.Run("ReadSite", () => _client.Sites.ReadSite(cancellationToken: c), c)).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the site's main currency; change the plan price instead.");
        // The site model may not list extra currencies reliably, so Maxio decides on one it does not list.
        if (site?.NonPrimaryCurrencies is { Count: > 0 } extra
            && !extra.Any(x => string.Equals(x, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{code} is not enabled as a currency on the billing site.");
        if (product.DefaultProductPricePointId is not int pp)
            throw new BillingException(409, "The plan has no default price point.");
        if ((product.TrialPriceInCents ?? 0) > 0 || (product.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "Plans with a trial or initial charge need role-specific currency prices, which are not supported.");

        async Task<CurrencyPrice?> Existing(CancellationToken f)
        {
            var point = (await _maxio.Run("ReadProductPricePoint", () => _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest { ProductId = planId, PricePointId = pp, CurrencyPrices = true },
                cancellationToken: f), f)).PricePoint;
            return point?.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase));
        }

        var existing = await Existing(c);
        CurrencyPrice? result;
        if (existing == null)
        {
            // The create contract declares the price as a whole number; keep the fractional part with an update.
            var whole = (int)decimal.Truncate(price.Value);
            if (whole <= 0)
                throw new BillingException(422, "Prices below 1 are not supported for a new currency price.");
            try
            {
                await _maxio.Run("CreateProductCurrencyPrices", () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pp,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: c), c);
            }
            catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504)
            {
                if (await Existing(c) == null) throw;
            }
            result = await Existing(c);
        }
        else
        {
            result = existing;
        }

        if (result?.Id is int rowId && (decimal?)result.Price != price)
        {
            await _maxio.Run("UpdateProductCurrencyPrices", () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pp,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = rowId, Price = (double)price.Value }]
                    }
                }, cancellationToken: c), c);
            result = await Existing(c);
        }

        if (result == null) throw new BillingException(502, "The billing system did not record the currency price.");
        return new CurrencyPriceDto(planId, code, (decimal)(result.Price ?? 0), result.FormattedPrice);
    }

    // ---- staff: next billing date -------------------------------------------------------------------

    public async Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateShape.IsMatch(date)
            || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "date must be in the future.");

        using var cts = Bounded(CancellationToken.None, write: true);
        var c = cts.Token;
        var s = await ReadSub(id, c);
        if (!Running(s)) throw Conflict(s, "set the billing date of");

        bool Matches(MaxioSubscription x) =>
            x.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;

        async Task<MaxioSubscription> Send(DateTimeOffset at)
        {
            try
            {
                await _maxio.Run("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, cancellationToken: c), c);
            }
            catch (BillingException ex) when (ex.StatusCode is 502 or 504)
            {
                _logger.LogWarning("Next billing date write for {Id} outcome unknown; re-reading", id);
            }
            return await ReadSub(id, c);
        }

        var after = await Send(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero));
        if (!Matches(after) && after.CurrentPeriodEndsAt is { } e)
            after = await Send(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), e.Offset));
        if (!Matches(after))
            throw new BillingException(502, "The billing system did not move the next billing date to the requested day.");
        return new NextBillingDto(id, after.CurrentPeriodEndsAt, StateText(after));
    }
}
