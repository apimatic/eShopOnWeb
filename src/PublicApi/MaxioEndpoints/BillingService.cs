using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record SubscriptionView(int Id, string? PlanHandle, string? PlanName, string State, bool Paid, long BalanceInCents,
    DateTimeOffset? NextBillingAt);

public record UsageEntry(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record UsageComponent(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName,
    IReadOnlyList<UsageEntry> Entries, decimal? Total);

public record UsageDay(string Date, IReadOnlyList<UsageComponent> Components, bool Truncated);

public record CurrencyPriceView(string Currency, decimal Price);

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every shopper operation is scoped to the identity
/// taken from the JWT; every write follows claim → Maxio call → record result.
/// </summary>
public class BillingService
{
    public const string CUSTOMER_REF_PREFIX = "eshop-user:";
    private const int MAX_USAGE_PAGES = 50;
    private const int USAGE_PER_PAGE = 200;
    private static readonly TimeSpan StaleLease = TimeSpan.FromSeconds(120);

    private readonly MaxioGateway _maxio;
    private readonly PlanCatalog _plans;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway maxio, PlanCatalog plans, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _plans = plans;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- shopper: plans & subscriptions

    public Task<(IReadOnlyList<PlanView> Plans, bool Truncated)> ListPlansAsync() => _plans.ListOfferedAsync();

    public async Task<SubscriptionView> SubscribeAsync(string userName, string planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioFailure(400, "planHandle is required.");

        var plan = await _plans.RequireByHandleAsync(planHandle.Trim());
        var customerRef = CustomerReference(userName);
        var customerId = await EnsureCustomerAsync(userName);

        var site = (await _maxio.CallAsync("Sites.ReadSite", (c, ct) => c.Sites.ReadSite(cancellationToken: ct))).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = $"{customerRef}|{plan.Handle}";

        var created = await Claimed(
            "subscription", reference, lease: false,
            conflict: $"You already have a subscription to '{plan.Handle}'; restart or switch it instead.",
            write: async () => (await _maxio.CallAsync("Subscriptions.CreateSubscription",
                (c, ct) => c.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: ct),
                (CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? b : null)).Subscription,
            reconcile: () => FindSubscriptionByReferenceAsync(reference));

        return ToView(created ?? throw new MaxioFailure(502, "Maxio returned no subscription."));
    }

    public async Task<SubscriptionView> GetAsync(string userName, int subscriptionId) =>
        ToView(await RequireOwnedAsync(userName, subscriptionId));

    public Task<SubscriptionView> PauseAsync(string userName, int id) =>
        StateChangeAsync(userName, id, "Subscriptions.Pause",
            sub =>
            {
                if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
                    return $"A {sub.State} subscription cannot be paused.";
                if (sub.NextAssessmentAt is { } next && next < DateTimeOffset.UtcNow.AddHours(24))
                    return "Maxio cannot pause a subscription that renews within 24 hours.";
                return null;
            },
            () => _maxio.CallAsync("SubscriptionStatus.PauseSubscription",
                (c, ct) => c.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? b : null),
            sub => sub.State == SubscriptionState.OnHold);

    public Task<SubscriptionView> ResumeAsync(string userName, int id) =>
        StateChangeAsync(userName, id, "Subscriptions.Resume",
            sub => sub.State == SubscriptionState.OnHold ? null : $"Only a paused subscription can be resumed (this one is {sub.State}).",
            () => _maxio.CallAsync("SubscriptionStatus.ResumeSubscription",
                (c, ct) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? b : null),
            sub => sub.State != SubscriptionState.OnHold);

    public Task<SubscriptionView> CancelAsync(string userName, int id) =>
        StateChangeAsync(userName, id, "Subscriptions.Cancel",
            sub => sub.State == SubscriptionState.Canceled ? "The subscription is already cancelled." : null,
            () => _maxio.CallAsync("SubscriptionStatus.CancelSubscription",
                (c, ct) => c.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (CancelSubscriptionError e) =>
                    e.TryGetCancelSubscriptionErrorResponse(out var b) ? b : null),
            sub => sub.State == SubscriptionState.Canceled);

    public async Task<SubscriptionView> RestartAsync(string userName, int id)
    {
        // Lease so that two restarts of the same subscription cannot both reach Maxio.
        return await Leased("restart", id.ToString(CultureInfo.InvariantCulture), "A restart is already in progress.",
            () => StateChangeAsync(userName, id, "Subscriptions.Restart",
                sub => sub.State == SubscriptionState.Canceled ? null : $"Only a cancelled subscription can be restarted (this one is {sub.State}).",
                // PreserveBalance: otherwise Maxio clears what the shopper still owes when it reactivates.
                () => _maxio.CallAsync("SubscriptionStatus.ReactivateSubscription",
                    (c, ct) => c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                    }, cancellationToken: ct),
                    (ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? b : null),
                sub => sub.State != SubscriptionState.Canceled));
    }

    public async Task<SubscriptionView> SwitchAsync(string userName, int id, string planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioFailure(400, "planHandle is required.");
        var target = await _plans.RequireByHandleAsync(planHandle.Trim());
        var current = await RequireOwnedAsync(userName, id);
        if (string.Equals(current.Product?.Handle, target.Handle, StringComparison.Ordinal))
            throw new MaxioFailure(409, "The subscription is already on that plan.");

        return await Leased("switch", id.ToString(CultureInfo.InvariantCulture), "A plan switch is already in progress.", async () =>
        {
            var live = current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing;
            try
            {
                if (live)
                {
                    await _maxio.CallAsync("SubscriptionProducts.MigrateSubscriptionProduct",
                        (c, ct) => c.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = target.Handle,
                                    PreservePeriod = true,
                                },
                            },
                        }, cancellationToken: ct),
                        (MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var b) ? b : null);
                }
                else
                {
                    // migrate refuses anything but active/trialing; a product change through the subscription
                    // update leaves the state (e.g. cancelled) untouched and puts the subscription on the new plan.
                    await _maxio.CallAsync("Subscriptions.UpdateSubscription",
                        (c, ct) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = target.Handle },
                            },
                        }, cancellationToken: ct),
                        (UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? b : null);
                }
            }
            catch (MaxioFailure f) when (f.UnknownOutcome)
            {
                // The write may have landed: settle it by re-reading before answering.
                var settled = await ReadSubscriptionAsync(id);
                if (!string.Equals(settled.Product?.Handle, target.Handle, StringComparison.Ordinal)) throw;
                return ToView(settled);
            }

            return ToView(await ReadSubscriptionAsync(id));
        });
    }

    public async Task<UsageDay> UsageAsync(string userName, int id, string? date)
    {
        if (string.IsNullOrWhiteSpace(date)
            || !DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioFailure(400, "date is required, formatted YYYY-MM-DD.");

        await RequireOwnedAsync(userName, id);

        var components = await _maxio.CallAsync("SubscriptionComponents.ListSubscriptionComponents",
            (c, ct) => c.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var since = new DateTimeOffset(day.Date, TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<UsageComponent>();
        var truncated = false;

        foreach (var item in components)
        {
            var comp = item.Component;
            if (comp?.ComponentId is null || comp.Kind != ComponentKind.MeteredComponent) continue;

            var entries = new List<UsageEntry>();
            for (var page = 1; ; page++)
            {
                if (page > MAX_USAGE_PAGES)
                {
                    truncated = true;
                    break;
                }

                var batch = await _maxio.CallAsync("SubscriptionComponents.ListUsages",
                    (c, ct) => c.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp.ComponentId.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = USAGE_PER_PAGE,
                    }, cancellationToken: ct));

                foreach (var u in batch.Select(b => b.Usage))
                {
                    // The window is in the site's time zone; CreatedAt comes back in that same offset.
                    if (u.CreatedAt is { } created && created.Date != day.Date) continue;
                    entries.Add(new UsageEntry(u.Id, QuantityText(u.Quantity), u.Memo, u.CreatedAt));
                }

                if (batch.Count < USAGE_PER_PAGE) break;
            }

            decimal? total = null;
            if (entries.All(e => decimal.TryParse(e.Quantity, NumberStyles.Any, CultureInfo.InvariantCulture, out _)))
                total = entries.Sum(e => decimal.Parse(e.Quantity!, NumberStyles.Any, CultureInfo.InvariantCulture));

            result.Add(new UsageComponent(comp.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName, entries, total));
        }

        return new UsageDay(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    // ---------------------------------------------------------------- staff

    public async Task<PlanView> AddPlanAsync(string? name, decimal monthlyPrice, int brandId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioFailure(400, "name is required.");
        if (monthlyPrice < 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new MaxioFailure(400, "monthlyPrice must be zero or more, with at most two decimals.");

        var brand = await _brands.GetByIdAsync(brandId)
                    ?? throw new MaxioFailure(422, $"Brand {brandId} does not exist in the catalog.");

        var familyHandle = PlanCatalog.FamilyHandle(brand.Id);
        await EnsureFamilyAsync(familyHandle, brand.Brand);

        var handle = $"eshop-{brand.Id}-{Slug(name)}";
        var cents = (long)decimal.Round(monthlyPrice * 100, 0);

        var product = await Claimed(
            "plan", handle, lease: false, conflict: $"A plan named '{name.Trim()}' already exists for that brand.",
            write: async () => (await _maxio.CallAsync("Products.CreateProduct",
                (c, ct) => c.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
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
                            // subscribers sign up without card details
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: ct),
                (CreateProductError e) => e.TryGetErrorListResponse1(out var b) ? b : null)).Product,
            reconcile: async () => (await _maxio.CallAsync("Products.ReadProductByHandle",
                (c, ct) => c.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product);

        return new PlanView(product.Id ?? 0, product.Handle ?? handle, product.Name ?? name.Trim(), product.Description,
            product.PriceInCents, product.Interval, product.IntervalUnit?.ToString(), brand.Id, brand.Brand);
    }

    public async Task<CurrencyPriceView> AddCurrencyPriceAsync(int planId, string? currency, decimal price)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new MaxioFailure(400, "currency is required.");
        if (price < 0) throw new MaxioFailure(400, "price must be zero or more.");
        var code = currency.Trim().ToUpperInvariant();

        await _plans.RequireByIdAsync(planId);

        var wire = ToWirePrice(price);

        var product = (await _maxio.CallAsync("Products.ReadProduct",
            (c, ct) => c.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId
                           ?? throw new MaxioFailure(502, "The plan has no default price point.");

        var saved = await Claimed<IReadOnlyList<CurrencyPrice>>(
            "currency-price", $"{planId}|{code}", lease: false, conflict: $"Plan {planId} is already priced in {code}.",
            write: async () => (await _maxio.CallAsync("ProductPricePoints.CreateProductCurrencyPrices",
                (c, ct) => c.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice { Currency = code, Price = wire, Role = CurrencyPriceRole.Baseline },
                        },
                    },
                }, cancellationToken: ct),
                (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var b) ? b : null)).CurrencyPrices,
            reconcile: async () =>
            {
                var pp = (await _maxio.CallAsync("ProductPricePoints.ReadProductPricePoint",
                    (c, ct) => c.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, cancellationToken: ct))).PricePoint;
                return pp.CurrencyPrices?.Where(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList() as IReadOnlyList<CurrencyPrice>;
            });

        var match = saved?.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceView(code, price);
    }

    public async Task<SubscriptionView> SetNextBillingDateAsync(int id, string? nextBillingDate)
    {
        if (string.IsNullOrWhiteSpace(nextBillingDate)
            || !DateTimeOffset.TryParseExact(nextBillingDate, new[] { "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
            throw new MaxioFailure(400, "nextBillingDate must be an ISO-8601 timestamp with an offset, e.g. 2027-01-15T12:00:00-05:00.");
        if (when <= DateTimeOffset.UtcNow) throw new MaxioFailure(422, "nextBillingDate must be in the future.");

        var sub = await ReadSubscriptionAsync(id);
        if (sub.Customer?.Reference is null || !sub.Customer.Reference.StartsWith(CUSTOMER_REF_PREFIX, StringComparison.Ordinal))
            throw new MaxioFailure(404, "Subscription not found.");
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw new MaxioFailure(409, $"The billing date of a {sub.State} subscription cannot be changed.");

        try
        {
            await _maxio.CallAsync("Subscriptions.UpdateSubscription",
                (c, ct) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                }, cancellationToken: ct),
                (UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? b : null);
        }
        catch (MaxioFailure f) when (f.UnknownOutcome)
        {
            var settled = await ReadSubscriptionAsync(id);
            if (!BillingDateIs(settled, when)) throw;
            return ToView(settled);
        }

        var after = await ReadSubscriptionAsync(id);
        if (!BillingDateIs(after, when))
            throw new MaxioFailure(502, "Maxio accepted the request but did not move the billing date.", true);
        return ToView(after);
    }

    // ---------------------------------------------------------------- internals

    private static bool BillingDateIs(Subscription s, DateTimeOffset when) =>
        (s.NextAssessmentAt is { } a && Math.Abs((a - when).TotalMinutes) < 1)
        || (s.CurrentPeriodEndsAt is { } e && Math.Abs((e - when).TotalMinutes) < 1);

    private static int ToWirePrice(decimal price)
    {
        // CreateProductCurrencyPrice.Price is an int in the SDK; only a whole amount can be expressed.
        if (decimal.Truncate(price) != price)
            throw new MaxioFailure(422, "A currency price must be a whole amount of that currency.");
        return checked((int)price);
    }

    private static string CustomerReference(string userName) => CUSTOMER_REF_PREFIX + userName.Trim().ToLowerInvariant();

    private static string? QuantityText(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        var slug = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug.Length > 60 ? slug[..60] : slug;
    }

    private static SubscriptionView ToView(Subscription s)
    {
        // balance_in_cents is the outstanding balance; an unknown balance is never reported as "paid".
        if (s.BalanceInCents is null) throw new MaxioFailure(502, "Maxio did not report the subscription balance.");
        return new SubscriptionView(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.ToString() ?? "unknown",
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id)
    {
        var response = await _maxio.CallAsync("Subscriptions.ReadSubscription",
            (c, ct) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return response.Subscription ?? throw new MaxioFailure(502, "Maxio returned no subscription.");
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference)
    {
        try
        {
            return (await _maxio.CallAsync("Subscriptions.FindSubscription",
                (c, ct) => c.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct),
                (FindSubscriptionError e) => e.TryGetNoContent(out var raw) ? raw : null)).Subscription;
        }
        catch (MaxioFailure f) when (f.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Ownership: the subscription must belong to the customer derived from the JWT identity. Otherwise 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(string userName, int id)
    {
        var notFound = new MaxioFailure(404, "Subscription not found.");
        var customerId = await FindCustomerIdAsync(CustomerReference(userName)) ?? throw notFound;

        var owned = await _maxio.CallAsync("Customers.ListCustomerSubscriptions",
            (c, ct) => c.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        if (!owned.Any(o => o.Subscription?.Id == id)) throw notFound;

        Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(id);
        }
        catch (MaxioFailure f) when (f.Status == 404)
        {
            throw notFound;
        }

        if (sub.Customer?.Id != customerId) throw notFound;
        return sub;
    }

    private async Task<SubscriptionView> StateChangeAsync(string userName, int id, string operation,
        Func<Subscription, string?> precondition, Func<Task> write, Func<Subscription, bool> done)
    {
        var sub = await RequireOwnedAsync(userName, id);
        if (precondition(sub) is { } why) throw new MaxioFailure(409, why);

        try
        {
            await write();
        }
        catch (MaxioFailure f) when (f.UnknownOutcome)
        {
            // The write may have landed: settle it by re-reading before answering.
            var settled = await ReadSubscriptionAsync(id);
            if (!done(settled)) throw;
            return ToView(settled);
        }

        _logger.LogInformation("{Operation} done for subscription {SubscriptionId}", operation, id);
        return ToView(await ReadSubscriptionAsync(id));
    }

    private async Task<int?> FindCustomerIdAsync(string reference)
    {
        try
        {
            var response = await _maxio.CallAsync("Customers.ReadCustomerByReference",
                (c, ct) => c.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return response.Customer.Id;
        }
        catch (MaxioFailure f) when (f.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName)
    {
        var reference = CustomerReference(userName);
        if (await FindCustomerIdAsync(reference) is { } existing) return existing;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null)
                    ?? throw new MaxioFailure(422, "Your account has no e-mail address, which billing requires.");
        var local = email.Split('@')[0];

        var claimed = await TryClaimAsync("customer", reference, StaleLease);
        if (!claimed)
        {
            // another request is creating this customer: wait for it
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(500);
                if (await FindCustomerIdAsync(reference) is { } other) return other;
            }
            throw new MaxioFailure(409, "Your billing account is being set up; try again shortly.");
        }

        try
        {
            try
            {
                var created = await _maxio.CallAsync("Customers.CreateCustomer",
                    (c, ct) => c.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = local,
                                LastName = "Shopper",
                                Email = email,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: ct),
                    (CreateCustomerError e) => e.TryGetCustomerErrorResponse1(out var b) ? b : null);
                return created.Customer.Id ?? throw new MaxioFailure(502, "Maxio returned a customer without an id.");
            }
            catch (MaxioFailure f) when (f.UnknownOutcome)
            {
                return await FindCustomerIdAsync(reference) ?? throw f;
            }
        }
        finally
        {
            await ReleaseClaimAsync("customer", reference);
        }
    }

    private async Task EnsureFamilyAsync(string handle, string name)
    {
        if (await FamilyExistsAsync(handle)) return;

        if (!await TryClaimAsync("family", handle, StaleLease))
        {
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(500);
                if (await FamilyExistsAsync(handle)) return;
            }
            throw new MaxioFailure(409, "The brand's plan family is being created; try again shortly.");
        }

        try
        {
            try
            {
                await _maxio.CallAsync("ProductFamilies.CreateProductFamily",
                    (c, ct) => c.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = name, Handle = handle },
                        },
                    }, cancellationToken: ct),
                    (CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var b) ? b : null);
            }
            catch (MaxioFailure f) when (f.UnknownOutcome || f.Status == 422)
            {
                // unknown outcome or "handle must be unique": settle by looking for it
                if (!await FamilyExistsAsync(handle)) throw;
            }
        }
        finally
        {
            await ReleaseClaimAsync("family", handle);
        }
    }

    private async Task<bool> FamilyExistsAsync(string handle)
    {
        var families = await _maxio.CallAsync("ProductFamilies.ListProductFamilies",
            (c, ct) => c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Any(f => string.Equals(f.ProductFamily.Handle, handle, StringComparison.Ordinal)
                                 && f.ProductFamily.ArchivedAt is null);
    }

    // ---------------------------------------------------------------- claims (claim -> SDK call -> record result)

    private async Task<T> Leased<T>(string kind, string key, string conflict, Func<Task<T>> body)
    {
        if (!await TryClaimAsync(kind, key, StaleLease)) throw new MaxioFailure(409, conflict);
        try
        {
            return await body();
        }
        finally
        {
            await ReleaseClaimAsync(kind, key);
        }
    }

    /// <summary>
    /// Claim, then write, then keep the claim on success. A refusal by Maxio releases it; an unknown outcome is
    /// settled with <paramref name="reconcile"/> (found: the write landed; absent: release so a retry can proceed).
    /// </summary>
    private async Task<T> Claimed<T>(string kind, string key, bool lease, string conflict, Func<Task<T>> write, Func<Task<T?>> reconcile)
        where T : class
    {
        if (!await TryClaimAsync(kind, key, lease ? StaleLease : null)) throw new MaxioFailure(409, conflict);

        var keep = true;
        try
        {
            return await write();
        }
        catch (MaxioFailure f) when (f.UnknownOutcome)
        {
            T? found = null;
            var settled = false;
            try
            {
                found = await reconcile();
                settled = true;
            }
            catch (MaxioFailure)
            {
                // could not settle: keep the claim, the outcome stays unknown
            }

            if (found is not null) return found;
            if (settled) keep = false;
            throw;
        }
        catch (MaxioFailure)
        {
            keep = false;
            throw;
        }
        finally
        {
            if (!keep || lease) await ReleaseClaimAsync(kind, key);
        }
    }

    private async Task<bool> TryClaimAsync(string kind, string key, TimeSpan? staleAfter)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioClaim { Kind = kind, Key = key, CreatedAt = DateTimeOffset.UtcNow };
            _db.MaxioClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync();
                return true;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            if (staleAfter is null) return false;
            var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.Key == key);
            if (existing is null || DateTimeOffset.UtcNow - existing.CreatedAt < staleAfter) return false;
            _db.MaxioClaims.Remove(existing); // a crashed lease: take it over
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                _db.Entry(existing).State = EntityState.Detached;
                return false;
            }
        }
        return false;
    }

    private async Task ReleaseClaimAsync(string kind, string key)
    {
        try
        {
            var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.Key == key);
            if (existing is null) return;
            _db.MaxioClaims.Remove(existing);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release claim {Kind}", kind);
        }
    }
}
