using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All Maxio-backed billing behaviour. Maxio is the system of record; nothing is stored locally.</summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 25;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, Converge converge,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> log)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _log = log;
    }

    // Reads follow the caller's abort token; writes run on the budget alone so a hang-up never cuts a write
    // Maxio may already be carrying out (the caller's retry then finds the record).
    private static CancellationTokenSource ForRead(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static CancellationTokenSource ForWrite() => new(Budget);

    private static bool IsNotFound(ApiException<RawError> ex) => ex.StatusCode == HttpStatusCode.NotFound;

    private static string Join(ErrorListResponse1? e) =>
        e is null ? "Billing system refused the request." : string.Join("; ", e.Errors);

    private static BillingException Refused(string message, Exception inner) =>
        new(422, message, fromProvider: true, inner);

    // ================= plans =================
    private async Task<(List<Product> products, bool truncated)> LiveProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p) => new(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents,
        p.PriceInCents is null ? null : p.PriceInCents / 100m, p.Interval, p.IntervalUnit?.Value);

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        using var cts = ForRead(ct);
        var (products, truncated) = await LiveProducts(cts.Token);
        return new PlanListResponse(products.Select(ToPlan).ToList(), truncated);
    }

    private async Task<Product> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw BillingException.BadRequest("planHandle is required.");
        var (products, truncated) = await LiveProducts(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalogue is too large to verify the plan.");
        throw BillingException.NotFound($"There is no plan '{handle}' you can subscribe to.");
    }

    // ================= customer =================
    private async Task<Customer> EnsureCustomer(string reference, CancellationToken ct)
    {
        return await _converge.Once<Customer>("cust:" + reference,
            async c =>
            {
                try
                {
                    return (await _client.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c)).Customer;
                }
                catch (ApiException<RawError> ex) when (IsNotFound(ex)) { return null; }
            },
            async c =>
            {
                if (!reference.Contains('@'))
                    throw BillingException.BadRequest("Your account name is not an e-mail address, so a billing customer cannot be created.");
                try
                {
                    var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = reference[..reference.IndexOf('@')],
                                LastName = "Shopper",
                                Email = reference,
                                Reference = reference
                            }
                        }
                    }, cancellationToken: c);
                    return r.Customer;
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex)
                {
                    throw Refused("Billing customer could not be created.", ex);
                }
            }, ct);
    }

    // ================= subscriptions =================
    private static readonly HashSet<string> DeadStates = new() { "canceled", "expired", "failed_to_create" };

    private static bool IsLive(Subscription s) => s.State is null || !DeadStates.Contains(s.State.Value);

    public async Task<SubscriptionDto> Subscribe(string reference, string? planHandle, CancellationToken ct)
    {
        using var cts = ForWrite();
        var t = cts.Token;
        var plan = await OfferedPlan(planHandle, t);
        var handle = plan.Handle!;
        var customer = await EnsureCustomer(reference, t);
        var customerId = customer.Id ?? throw new BillingException(502, "Billing customer has no id.");
        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var sub = await _converge.Once<Subscription>($"sub:{reference}:{handle}",
            async c =>
            {
                var list = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c);
                return list.Select(x => x.Subscription).FirstOrDefault(s =>
                    s is not null && IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));
            },
            async c =>
            {
                try
                {
                    return (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = $"eshop:{reference}:{handle}"
                            }
                        }
                    }, cancellationToken: c)).Subscription;
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
                {
                    throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Subscription could not be created.", ex);
                }
            }, t);
        _log.LogInformation("Subscription {SubscriptionId} held by {Customer} on {Plan}", sub.Id, reference, handle);
        return await ToDto(sub, t);
    }

    /// <summary>Reads a subscription; when <paramref name="owner"/> is given it must belong to that customer.</summary>
    private async Task<Subscription> Load(int subscriptionId, string? owner, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (IsNotFound(ex))
        {
            throw BillingException.NotFound("Subscription not found.");
        }
        if (owner is not null &&
            !string.Equals(sub.Customer?.Reference, owner, StringComparison.OrdinalIgnoreCase))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    public async Task<SubscriptionDto> Get(string owner, int id, CancellationToken ct)
    {
        using var cts = ForRead(ct);
        return await ToDto(await Load(id, owner, cts.Token), cts.Token);
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var (paid, complete) = await IsPaid(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.Product?.Id,
            paid, complete, s.BalanceInCents ?? 0, s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    /// <summary>Paid = owes nothing: no balance, not in a dunning/unpaid state, no open invoice with an amount due.</summary>
    private async Task<(bool paid, bool complete)> IsPaid(Subscription s, CancellationToken ct)
    {
        var state = s.State?.Value;
        if ((s.BalanceInCents ?? 0) > 0) return (false, true);
        if (state is "past_due" or "unpaid" or "soft_failure" or "suspended") return (false, true);
        if (s.Id is null) return (false, false);
        try
        {
            foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Pending, InvoiceStatus.Processing })
            {
                for (var page = 1; ; page++)
                {
                    var r = await _client.Invoices.ListInvoices(new ListInvoicesRequest
                    {
                        SubscriptionId = s.Id, Status = status, Page = page, PerPage = PageSize
                    }, cancellationToken: ct);
                    var invoices = r.Invoices ?? [];
                    foreach (var inv in invoices)
                        if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                            return (false, true);
                    if (invoices.Count < PageSize) break;
                    if (page >= MaxInvoicePages) return (false, false);
                }
            }
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            _log.LogWarning("Invoices of subscription {Id} unreadable ({Status}); paid decided on balance and state", s.Id, (int)ex.StatusCode);
            return (true, false);
        }
        return (true, true);
    }

    /// <summary>Runs a state change once; a refusal or a lost connection is settled by re-reading the subscription.</summary>
    private async Task<SubscriptionDto> Act(string? owner, int id, Func<Subscription, bool> done,
        Func<Subscription, BillingException?> guard, Func<Subscription, CancellationToken, Task<Subscription>> write)
    {
        using var cts = ForWrite();
        var t = cts.Token;
        var sub = await Load(id, owner, t);
        if (done(sub)) return await ToDto(sub, t);
        if (guard(sub) is { } refusal) throw refusal;
        try
        {
            sub = await write(sub, t);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException || ex is BillingException { FromProvider: true })
        {
            var again = await Load(id, owner, t);
            if (done(again)) return await ToDto(again, t);
            throw;
        }
        return await ToDto(sub, t);
    }

    private static bool Is(Subscription s, params string[] states) => s.State is not null && states.Contains(s.State.Value);

    public Task<SubscriptionDto> Pause(string owner, int id) =>
        Act(owner, id, s => Is(s, "on_hold"),
            s => Is(s, "canceled", "expired") ? BillingException.Conflict("A cancelled subscription cannot be paused.") : null,
            async (s, t) =>
            {
                try { return (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription; }
                catch (ApiException<MaxioAdvancedBilling.Errors.PauseSubscriptionError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Subscription cannot be paused.", ex); }
            });

    public Task<SubscriptionDto> Resume(string owner, int id) =>
        Act(owner, id, s => Is(s, "active", "trialing", "past_due", "assessing"),
            s => Is(s, "on_hold") ? null : BillingException.Conflict("Only a paused subscription can be resumed; restart a cancelled one instead."),
            async (s, t) =>
            {
                try { return (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription; }
                catch (ApiException<MaxioAdvancedBilling.Errors.ResumeSubscriptionError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Subscription cannot be resumed.", ex); }
            });

    public Task<SubscriptionDto> Cancel(string owner, int id) =>
        Act(owner, id, s => Is(s, "canceled", "expired"), _ => null,
            async (s, t) =>
            {
                try { return (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription; }
                catch (ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError> ex)
                {
                    var msg = "Subscription cannot be cancelled.";
                    if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var u) && u.TryGetErrorListResponse1(out var l))
                        msg = Join(l);
                    throw Refused(msg, ex);
                }
            });

    public Task<SubscriptionDto> Restart(string owner, int id) =>
        Act(owner, id, s => Is(s, "active", "trialing", "past_due", "assessing"),
            s => Is(s, "canceled", "unpaid", "trial_ended") ? null
                : Is(s, "on_hold") ? BillingException.Conflict("This subscription is paused; resume it instead.")
                : BillingException.Conflict("Only a cancelled subscription can be restarted."),
            async (s, t) =>
            {
                try
                {
                    return (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                    }, cancellationToken: t)).Subscription;
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Subscription cannot be restarted.", ex); }
            });

    public async Task<SubscriptionDto> Switch(string owner, int id, string? planHandle, CancellationToken ct)
    {
        using (var chk = ForRead(ct)) await OfferedPlan(planHandle, chk.Token);
        var target = planHandle!.Trim();
        return await Act(owner, id, s => s.Product?.Handle == target, _ => null,
            async (s, t) =>
            {
                try
                {
                    if (Is(s, "active", "trialing"))
                        return (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = true }
                            }
                        }, cancellationToken: t)).Subscription;
                    return (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                    }, cancellationToken: t)).Subscription;
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Plan cannot be switched.", ex); }
                catch (ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Plan cannot be switched.", ex); }
            });
    }

    // ================= usage =================
    public async Task<UsageResponse> Usage(string owner, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required in the form YYYY-MM-DD.");
        using var cts = ForRead(ct);
        var t = cts.Token;
        await Load(id, owner, t);
        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        var result = new List<UsageComponentDto>();
        var anyTruncated = false;
        var since = new DateTimeOffset(DateTime.SpecifyKind(day.AddDays(-1), DateTimeKind.Unspecified), TimeSpan.Zero);
        var until = new DateTimeOffset(DateTime.SpecifyKind(day.AddDays(2), DateTimeKind.Unspecified), TimeSpan.Zero);
        foreach (var c in components.Select(x => x.Component).Where(c => c is { ComponentId: not null, ArchivedAt: null }))
        {
            if (c!.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) continue;
            decimal total = 0; var truncated = false;
            for (var page = 1; ; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c.ComponentId!.Value),
                    SinceDate = since, UntilDate = until, Page = page, PerPage = PageSize
                }, cancellationToken: t);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt is null || u.CreatedAt.Value.Date != day.Date) continue;
                    total += Quantity(u.Quantity);
                }
                if (usages.Count < PageSize) break;
                if (page >= MaxUsagePages) { truncated = true; break; }
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(c.ComponentId, c.ComponentHandle, c.Name, c.UnitName, c.Kind?.Value, total, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static decimal Quantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ================= staff =================
    private static string Slug(string s) =>
        Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw BillingException.BadRequest("name is required.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw BillingException.BadRequest("brand is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice <= 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw BillingException.BadRequest("monthlyPrice must be a positive amount with at most two decimals.");
        var slugName = Slug(req.Name);
        if (slugName.Length == 0) throw BillingException.BadRequest("name must contain letters or digits.");

        using var cts = ForWrite();
        var t = cts.Token;
        var brands = await _brands.ListAsync(t);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(req.Brand, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null)
                    ?? throw BillingException.BadRequest($"'{req.Brand}' is not a brand in the catalog.");

        var familyHandle = $"eshop-brand-{brand.Id}";
        var family = await _converge.Once<ProductFamily>("fam:" + familyHandle,
            async c => (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle),
            async c =>
            {
                try
                {
                    return (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                        }
                    }, cancellationToken: c)).ProductFamily!;
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.CreateProductFamilyError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Brand family could not be created.", ex); }
            }, t);

        var cents = (long)decimal.Round(req.MonthlyPrice.Value * 100m, 0);
        var handle = $"eshop-{brand.Id}-{slugName}";
        var product = await _converge.Once<Product>("prod:" + handle,
            async c => await ReadProductByHandle(handle, c),
            async c =>
            {
                try
                {
                    return (await _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = req.Name.Trim(),
                                Handle = handle,
                                Description = req.Name.Trim(),
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month
                            }
                        }
                    }, cancellationToken: c)).Product;
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.CreateProductError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Plan could not be created.", ex); }
            }, t);
        if (product.PriceInCents != cents)
            throw BillingException.Conflict($"A plan named '{req.Name}' already exists for brand '{brand.Brand}' at another price.");
        return ToPlan(product);
    }

    private async Task<Product?> ReadProductByHandle(string handle, CancellationToken ct)
    {
        try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product; }
        catch (ApiException<RawError> ex) when (IsNotFound(ex)) { return null; }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw BillingException.BadRequest("currency must be a three-letter code.");
        if (req.Price is null || req.Price <= 0) throw BillingException.BadRequest("price must be positive.");
        var price = req.Price.Value;
        if (decimal.Round(price, 2) != price) throw BillingException.BadRequest("price must have at most two decimals.");
        using var cts = ForWrite();
        var t = cts.Token;

        Product product;
        try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product; }
        catch (ApiException<RawError> ex) when (IsNotFound(ex)) { throw BillingException.NotFound("Plan not found."); }
        if (product.ArchivedAt is not null) throw BillingException.Conflict("Plan is archived.");

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw BillingException.BadRequest($"{currency} is the shop's main currency; use the plan price.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw BillingException.BadRequest($"Currency {currency} is not enabled at the billing site.");

        var pricePoint = await DefaultPricePoint(product, t);

        await _converge.Once<object>($"cur:{planId}:{currency}",
            async c =>
            {
                var pp = await DefaultPricePoint(product, c);
                var cp = pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
                return cp is not null && (decimal)(cp.Price ?? -1) == price ? new object() : null;
            },
            async c =>
            {
                try
                {
                    var pp = await DefaultPricePoint(product, c);
                    var current = pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    if (current is null)
                    {
                        var created = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePoint.Id!.Value,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice
                                {
                                    Currency = currency, Price = (int)Math.Truncate(price), Role = CurrencyPriceRole.Baseline
                                }]
                            }
                        }, cancellationToken: c);
                        current = created.CurrencyPrices.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
                        if (current is not null && (decimal)(current.Price ?? -1) == price) return new object();
                    }
                    if (current?.Id is null) throw new BillingException(502, "Billing system did not return the currency price.");
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePoint.Id!.Value,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price }]
                        }
                    }, cancellationToken: c);
                    return new object();
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError> ex)
                { throw Refused("Currency price was refused by the billing system.", ex); }
                catch (ApiException<MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError> ex)
                { throw Refused("Currency price was refused by the billing system.", ex); }
            }, t);
        return new CurrencyPriceDto(planId, currency, price);
    }

    private async Task<ProductPricePoint> DefaultPricePoint(Product product, CancellationToken ct)
    {
        for (var page = 1; page <= 10; page++)
        {
            var r = await _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            {
                ProductId = ProductIdModel.Int(product.Id!.Value), Page = page, PerPage = 100, CurrencyPrices = true
            }, cancellationToken: ct);
            var pts = r.PricePoints ?? [];
            var hit = pts.FirstOrDefault(p => p.Id == product.DefaultProductPricePointId)
                      ?? pts.FirstOrDefault(p => p.Type == PricePointType.Default);
            if (hit is not null) return hit;
            if (pts.Count < 100) break;
        }
        throw BillingException.Conflict("The plan has no default price point to price in another currency.");
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required in the form YYYY-MM-DD.");
        return await Act(null, id,
            s => s.NextAssessmentAt is { } n && n.Date == day.Date,
            s =>
            {
                if (s.NextAssessmentAt is null)
                    return BillingException.Unprocessable("This subscription is not being billed (cancelled, paused or not started), so it has no next billing date.");
                var today = DateTimeOffset.UtcNow.ToOffset(s.NextAssessmentAt.Value.Offset).Date;
                if (day.Date <= today) return BillingException.BadRequest("date must be in the future.");
                return null;
            },
            async (s, t) =>
            {
                var cur = s.NextAssessmentAt!.Value;
                var target = new DateTimeOffset(day.Date + cur.TimeOfDay, cur.Offset);
                try
                {
                    return (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                    }, cancellationToken: t)).Subscription;
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> ex)
                { throw Refused(ex.Error.TryGetErrorListResponse1(out var e) ? Join(e) : "Next billing date was refused.", ex); }
            });
    }
}
