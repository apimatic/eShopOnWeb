using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record Shopper(string Name);

public record PlanDto(int Id, string Handle, string Name, decimal Price, string Brand, string Interval);
public record PlansResult(IReadOnlyList<PlanDto> Plans, bool IsComplete);
public record SubscriptionDto(int Id, int? PlanId, string? PlanHandle, string? PlanName, string State, bool Paid,
    long BalanceInCents, DateTimeOffset? NextBillingAt);
public record UsageItemDto(long? Id, string Quantity, string? Memo, DateTimeOffset? RecordedAt);
public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, IReadOnlyList<UsageItemDto> Usages, decimal TotalQuantity);
public record UsageResult(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool IsComplete);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
public record NextBillingDateDto(int SubscriptionId, string State, string NextBillingDate);

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record). Every method answers with a result or
/// throws <see cref="BillingException"/> carrying a 4xx/5xx and a reason.
/// </summary>
public sealed class MaxioBillingService : IDisposable
{
    public const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;
    // One budget for everything a request does against Maxio. A caller hanging up never cuts a write
    // the provider is already carrying out.
    private readonly CancellationTokenSource _budget = new(TimeSpan.FromSeconds(90));
    private CancellationToken Ct => _budget.Token;

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    public void Dispose() => _budget.Dispose();

    // ---------------------------------------------------------------- error boundary

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time. Try again; a request you repeated may already have been carried out.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable. Try again later; a request you sent may already have been carried out.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were not applied");
            throw new BillingException(502, "The billing system is not available (server configuration).", ex);
        }
        catch (ApiException ex)
        {
            var detail = Details(ex);
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", (int)ex.StatusCode, ex.Method, ex.RequestUri, detail);
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
                throw new BillingException(502, "The billing system answered with something this app could not read.", ex);
            throw status switch
            {
                404 => new BillingException(404, detail ?? "Not found in the billing system.", ex),
                409 => new BillingException(409, detail ?? "The billing system refused the request in the current state.", ex),
                401 or 403 => new BillingException(502, "The billing system is not available (server configuration).", ex),
                429 => new BillingException(503, "The billing system is busy. Try again shortly.", ex),
                >= 400 and < 500 => new BillingException(422, detail ?? "The billing system rejected the request.", ex),
                _ => new BillingException(502, "The billing system failed to process the request.", ex),
            };
        }
    }

    private static string? Details(ApiException ex)
    {
        IReadOnlyList<string>? errors = ex switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponseModel(out var m) && m.Errors != null
                ? m.Errors.Select(kv => $"{kv.Key}: {kv.Value.ToString()}").ToList() : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponseModel(out var m) && m.Errors != null
                ? m.Errors.Select(kv => $"{kv.Key}: {kv.Value.ToString()}").ToList() : null,
            _ => null,
        };
        return errors is { Count: > 0 } ? string.Join("; ", errors) : null;
    }

    // ---------------------------------------------------------------- shared helpers

    private async Task<(bool Relationship, IReadOnlyList<string> NonPrimary, string? Primary)> Site()
    {
        var site = (await _client.Sites.ReadSite(cancellationToken: Ct)).Site;
        return (site.RelationshipInvoicingEnabled == true, site.NonPrimaryCurrencies ?? [], site.Currency);
    }

    private static string Slug(string value)
    {
        var s = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    private static PlanDto ToPlan(Product p, string brand) => new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "",
        (p.PriceInCents ?? 0) / 100m, brand, $"{p.Interval} {p.IntervalUnit}");

    /// <summary>The plans this app offers: non-archived products of the brand families it created.</summary>
    private async Task<(List<(Product Product, string Brand)> Plans, bool Complete)> Offered()
    {
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct);
        var plans = new List<(Product, string)>();
        var complete = true;
        foreach (var f in families.Select(f => f.ProductFamily)
                     .Where(f => f?.Id != null && f.Handle != null && f.Handle.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)))
        {
            var page = 1;
            while (true)
            {
                if (page > MAX_PAGES) { complete = false; break; }
                IReadOnlyList<ProductResponse> items;
                try
                {
                    items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = f!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = PER_PAGE,
                    }, cancellationToken: Ct);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { break; }
                if (items.Count == 0) break;
                plans.AddRange(items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null && p.Id != null)
                    .Select(p => (p!, f!.Name ?? "")));
                page++;
            }
        }
        return (plans, complete);
    }

    private async Task<(Product Product, string Brand)> OfferedPlan(Func<Product, bool> match, string what)
    {
        var (plans, complete) = await Offered();
        foreach (var p in plans)
            if (match(p.Product)) return p;
        if (!complete) throw new BillingException(503, "The list of plans could not be read completely; try again.");
        throw new BillingException(422, $"{what} is not a plan this shop offers.");
    }

    private async Task<Subscription> Owned(int id, Shopper shopper)
    {
        try
        {
            var sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription;
            if (!string.Equals(sub.Customer?.Reference, shopper.Name, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(404, "No such subscription.");
            return sub;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "No such subscription.");
        }
    }

    private async Task<bool> IsPaid(Subscription sub)
    {
        if ((sub.BalanceInCents ?? 0) != 0) return false;
        // On Relationship Invoicing sites what is owed also sits on open invoices.
        if (sub.Id == null || !(await Site()).Relationship) return true;
        for (var page = 1; page <= 20; page++)
        {
            var invoices = (await _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PER_PAGE,
            }, cancellationToken: Ct)).Invoices;
            foreach (var inv in invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (invoices.Count < PER_PAGE) return true;
        }
        return false; // cannot prove nothing is owed
    }

    private async Task<SubscriptionDto> Dto(Subscription sub) => new(
        sub.Id ?? 0, sub.Product?.Id, sub.Product?.Handle, sub.Product?.Name, sub.State?.Value ?? "unknown",
        await IsPaid(sub), sub.BalanceInCents ?? 0, sub.CurrentPeriodEndsAt);

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State != null && states.Any(st => st == s.State);

    // ---------------------------------------------------------------- features

    public Task<PlansResult> ListPlans() => Guard(async () =>
    {
        var (plans, complete) = await Offered();
        return new PlansResult(plans.Select(p => ToPlan(p.Product, p.Brand)).OrderBy(p => p.Brand).ThenBy(p => p.Price).ToList(), complete);
    });

    public Task<(SubscriptionDto Subscription, bool Created)> Subscribe(Shopper shopper, string? planHandle) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var (plan, _) = await OfferedPlan(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase), $"Plan '{planHandle}'");
        var planId = plan.Id!.Value;

        var customerId = await CustomerId(shopper);
        var created = false;
        var sub = await _converge.Once($"sub:{shopper.Name}:{planId}",
            async _ => await FindSubscription(customerId, planId),
            async _ =>
            {
                var rel = (await Site()).Relationship;
                var res = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductId = planId,
                            CustomerId = customerId,
                            // No card is asked for: the shopper is invoiced / pays by remittance.
                            PaymentCollectionMethod = rel ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                        }
                    }
                }, cancellationToken: Ct);
                created = true;
                return res.Subscription;
            }, Ct);
        return (await Dto(sub), created);
    });

    private async Task<Subscription?> FindSubscription(int customerId, int planId)
    {
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var subs = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = page,
                PerPage = PER_PAGE,
            }, cancellationToken: Ct);
            foreach (var s in subs.Select(x => x.Subscription))
            {
                if (s.Product?.Id == planId && !Is(s, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
                    return s;
            }
            if (subs.Count < PER_PAGE) return null;
        }
        throw new BillingException(503, "Existing subscriptions could not be read completely; try again.");
    }

    private async Task<int> CustomerId(Shopper shopper)
    {
        var customer = await _converge.Once($"cust:{shopper.Name}",
            async _ => await FindCustomer(shopper.Name),
            async _ =>
            {
                var user = await _users.FindByNameAsync(shopper.Name);
                var email = user?.Email;
                if (string.IsNullOrWhiteSpace(email) && shopper.Name.Contains('@')) email = shopper.Name;
                if (string.IsNullOrWhiteSpace(email))
                    throw new BillingException(422, "The shopper has no email address on file, which billing requires.");
                var local = email.Split('@')[0];
                var parts = Regex.Split(local, "[._\\-\\s]+").Where(p => p.Length > 0).ToArray();
                static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
                var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
                var last = parts.Length > 1 ? Cap(parts[^1]) : "Shopper";
                var res = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = shopper.Name }
                    }
                }, cancellationToken: Ct);
                return res.Customer;
            }, Ct);
        return customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");
    }

    private async Task<Customer?> FindCustomer(string reference)
    {
        try
        {
            var res = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: Ct);
            return string.Equals(res.Customer.Reference, reference, StringComparison.OrdinalIgnoreCase) ? res.Customer : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<SubscriptionDto> Get(Shopper shopper, int id) => Guard(async () => await Dto(await Owned(id, shopper)));

    public Task<SubscriptionDto> Pause(Shopper shopper, int id) => Guard(async () =>
    {
        var sub = await _converge.Once($"pause:{shopper.Name}:{id}",
            async _ => { var s = await Owned(id, shopper); return Is(s, SubscriptionState.OnHold) ? s : null; },
            async _ =>
            {
                var s = await Owned(id, shopper);
                if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
                    throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be paused.");
                if (s.CurrentPeriodEndsAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                    throw new BillingException(409, "The subscription is billed within 24 hours and cannot be paused until after that.");
                return (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription;
            }, Ct);
        return await Dto(sub);
    });

    public Task<SubscriptionDto> Resume(Shopper shopper, int id) => Guard(async () =>
    {
        var sub = await _converge.Once($"resume:{shopper.Name}:{id}",
            async _ => { var s = await Owned(id, shopper); return Is(s, SubscriptionState.Active, SubscriptionState.Trialing) && s.PreviousState == SubscriptionState.OnHold ? s : null; },
            async _ =>
            {
                var s = await Owned(id, shopper);
                if (!Is(s, SubscriptionState.OnHold))
                    throw new BillingException(409, "The subscription is not paused.");
                return (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription;
            }, Ct);
        return await Dto(sub);
    });

    public Task<SubscriptionDto> Cancel(Shopper shopper, int id) => Guard(async () =>
    {
        var sub = await _converge.Once($"cancel:{shopper.Name}:{id}",
            async _ => { var s = await Owned(id, shopper); return Is(s, SubscriptionState.Canceled) ? s : null; },
            async _ =>
            {
                var s = await Owned(id, shopper);
                if (Is(s, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
                    throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be cancelled.");
                return (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription;
            }, Ct);
        return await Dto(sub);
    });

    private static readonly SubscriptionState[] Restartable = [SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded];

    private async Task<Subscription> Reactivate(int id) => (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
    {
        SubscriptionId = id,
        Body = new ReactivateSubscriptionRequest
        {
            Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true),
            // Without this the balance owed at cancellation is dropped and the subscription would turn "paid".
            PreserveBalance = true,
        }
    }, cancellationToken: Ct)).Subscription;

    public Task<SubscriptionDto> Restart(Shopper shopper, int id) => Guard(async () =>
    {
        var sub = await _converge.Once($"restart:{shopper.Name}:{id}",
            async _ => { var s = await Owned(id, shopper); return Is(s, SubscriptionState.Active, SubscriptionState.Trialing) && s.PreviousState != null && Restartable.Any(r => r == s.PreviousState) ? s : null; },
            async _ =>
            {
                var s = await Owned(id, shopper);
                if (!Is(s, Restartable))
                    throw new BillingException(409, "Only a cancelled subscription can be restarted.");
                return await Reactivate(id);
            }, Ct);
        return await Dto(sub);
    });

    public Task<SubscriptionDto> Switch(Shopper shopper, int id, string? planHandle) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        await Owned(id, shopper);
        var (plan, _) = await OfferedPlan(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase), $"Plan '{planHandle}'");
        var planId = plan.Id!.Value;
        var sub = await _converge.Once($"switch:{shopper.Name}:{id}:{planId}",
            async _ => { var s = await Owned(id, shopper); return s.Product?.Id == planId && !Is(s, Restartable) ? s : null; },
            async _ =>
            {
                var s = await Owned(id, shopper);
                if (Is(s, Restartable)) s = await Reactivate(id); // a cancelled subscription is put back first
                if (s.Product?.Id == planId) return s;
                if (Is(s, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
                    throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be switched.");
                if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
                    return (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductId = planId, PreservePeriod = true }
                        }
                    }, cancellationToken: Ct)).Subscription;
                return (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductId = planId } }
                }, cancellationToken: Ct)).Subscription;
            }, Ct);
        return await Dto(sub);
    });

    public Task<UsageResult> Usage(Shopper shopper, int id, string? date) => Guard(async () =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");
        await Owned(id, shopper);
        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: Ct);
        var complete = true;
        var result = new List<UsageComponentDto>();
        var from = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null && c.ArchivedAt == null
                     && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
        {
            var items = new List<UsageItemDto>();
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { complete = false; break; }
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(c.ComponentId!.Value),
                    SinceDate = from,
                    UntilDate = until,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: Ct);
                if (usages.Count == 0) break;
                foreach (var u in usages.Select(x => x.Usage).Where(u => u?.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) == day))
                    items.Add(new UsageItemDto(u!.Id, QuantityText(u.Quantity), u.Memo, u.CreatedAt));
            }
            result.Add(new UsageComponentDto(c.ComponentId!.Value, c.Name, c.UnitName, items,
                items.Sum(i => decimal.TryParse(i.Quantity, NumberStyles.Number, CultureInfo.InvariantCulture, out var q) ? q : 0m)));
        }
        return new UsageResult(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, complete);
    });

    private static string QuantityText(QuantityAllocationPreviewItem? q) =>
        q == null ? "0" : q.TryGetInt(out var i) ? i.ToString(CultureInfo.InvariantCulture) : q.TryGetString(out var s) ? s : "0";

    // ---------------------------------------------------------------- staff

    public Task<(PlanDto Plan, bool Created)> CreatePlan(string? name, decimal? price, string? brand) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price) throw new BillingException(400, "price must be a positive monthly amount with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        var all = await _brands.ListAsync(Ct);
        var catalogBrand = all.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
                           ?? (int.TryParse(brand, out var bid) ? all.FirstOrDefault(b => b.Id == bid) : null);
        if (catalogBrand == null)
            throw new BillingException(422, $"'{brand}' is not a brand in the shop's catalog ({string.Join(", ", all.Select(b => b.Brand))}).");

        var familyHandle = BRAND_FAMILY_PREFIX + catalogBrand.Id;
        var handle = Slug(name);
        var cents = (long)decimal.Round(price.Value * 100m);
        var created = false;

        var product = await _converge.Once($"plan:{familyHandle}:{handle}",
            async _ =>
            {
                var existing = await FindProduct(handle);
                if (existing == null) return null;
                if (existing.ProductFamily?.Handle == familyHandle && existing.PriceInCents == cents) return existing;
                throw new BillingException(409, $"A plan with handle '{handle}' already exists with different details.");
            },
            async _ =>
            {
                await EnsureFamily(familyHandle, catalogBrand.Brand);
                created = true;
                return (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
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
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: Ct)).Product;
            }, Ct);
        return (ToPlan(product, catalogBrand.Brand), created);
    });

    private async Task<Product?> FindProduct(string handle)
    {
        try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: Ct)).Product; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task EnsureFamily(string handle, string brandName)
    {
        await _converge.Once($"family:{handle}",
            async _ => (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle),
            async _ =>
            {
                try
                {
                    return (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                    }, cancellationToken: Ct)).ProductFamily;
                }
                catch (ApiException<CreateProductFamilyError> ex) when ((int)ex.StatusCode == 422)
                {
                    // The brand name may already be taken by a family this app did not create.
                    return (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = $"{brandName} (shop brand)", Handle = handle } }
                    }, cancellationToken: Ct)).ProductFamily;
                }
            }, Ct);
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$")) throw new BillingException(400, "currency must be a 3-letter code.");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price) throw new BillingException(400, "price must be positive with at most 2 decimals.");
        currency = currency.Trim().ToUpperInvariant();
        var (plan, _) = await OfferedPlan(p => p.Id == planId, $"Plan {planId}");
        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no price point to price.");
        var site = await Site();
        if (string.Equals(site.Primary, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the shop's main currency; plans are already priced in it.");
        // Whether the currency is enabled on the site is Maxio's call; its refusal is passed on as a 422 with its reason.

        async Task<CurrencyPrice?> Current() =>
            (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductId.Int(planId),
                PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: Ct)).PricePoint.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        var stored = await _converge.Once($"ccy:{planId}:{currency}",
            async _ => await Current() is { } c && c.Price is { } p && (decimal)p == price ? c : null,
            async _ =>
            {
                var existing = await Current();
                int? priceId = existing?.Id;
                if (existing == null)
                {
                    var made = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Truncate(price.Value), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: Ct);
                    priceId = made.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id;
                }
                if (priceId != null && (existing == null || existing.Price != (double?)price))
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = priceId.Value, Price = (double)price.Value }] }
                    }, cancellationToken: Ct);
                }
                return await Current() ?? throw new BillingException(502, "The currency price could not be read back from the billing system.");
            }, Ct);
        return new CurrencyPriceDto(planId, currency, (decimal)(stored.Price ?? 0), stored.FormattedPrice);
    });

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date) => Guard(async () =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");

        async Task<Subscription> Read()
        {
            try { return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription; }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "No such subscription."); }
        }

        var sub = await _converge.Once($"nbd:{id}:{day:yyyy-MM-dd}",
            async _ => { var s = await Read(); return s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day ? s : null; },
            async _ =>
            {
                var s = await Read();
                if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
                    throw new BillingException(409, $"A subscription that is {s.State?.Value} is not billed on a schedule, so no billing date can be set.");
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { NextBillingAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero) }
                    }
                }, cancellationToken: Ct);
                return await Read();
            }, Ct);
        return new NextBillingDateDto(id, sub.State?.Value ?? "unknown",
            sub.CurrentPeriodEndsAt is { } end ? DateOnly.FromDateTime(end.DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    });
}
