using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, decimal Price, int? Interval,
    string? IntervalUnit, int? BrandId, string? Brand);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, int? PlanId, string? PlanHandle, string? PlanName, bool? Paid,
    bool? PaidCheckComplete, long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt,
    string? PaymentCollectionMethod);

public record UsageComponentDto(int? ComponentId, string? Name, string? Kind, string? UnitName, decimal Quantity,
    bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>Billing logic: the app's rules on top of Maxio, the billing system of record.</summary>
public class BillingService
{
    public const string BrandFamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioGateway _gw;
    private readonly OperationClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioGateway gw, OperationClaims claims,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, IMemoryCache cache,
        ILogger<BillingService> logger)
    {
        _client = client;
        _gw = gw;
        _claims = claims;
        _brands = brands;
        _users = users;
        _cache = cache;
        _logger = logger;
    }

    // ---------- error body readers (inside the typed catch of the gateway) ----------
    private static string? Elr(ErrorListResponse1? b) => b == null ? null : string.Join("; ", b.Errors);
    private static string? Js(object? b) => b == null ? null : JsonSerializer.Serialize(b);
    private static string? Cancel(CancelSubscriptionError e)
        => e.TryGetCancelSubscriptionErrorResponse(out var u)
            ? (u.TryGetErrorListResponse1(out var l) ? Elr(l) : u.TryGetSingleErrorResponse1(out var s) ? s.Error : null)
            : null;

    // ---------- identity ----------
    private static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return name.Trim();
    }

    private static string CustomerReference(ClaimsPrincipal user) => "eshop:" + UserName(user).ToLowerInvariant();

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _gw.RunAsync("ReadCustomerByReference",
                t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing;

        var name = UserName(user);
        var email = (await _users.FindByNameAsync(name))?.Email;
        if (string.IsNullOrWhiteSpace(email) && MailAddress.TryCreate(name, out var addr) && addr.Address == name)
            email = name;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Cannot determine an email address for this user, so no billing customer can be created.");
        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(local) ? "Shopper" : local;

        await using var claim = await _claims.ClaimAsync($"customer:{reference}", ct);
        // Another request may have created it while we waited for the claim.
        existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing;

        var created = await _gw.RunAsync<CustomerResponse, CreateCustomerError>("CreateCustomer",
            t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference }
                }
            }, cancellationToken: t),
            e => e.TryGetCustomerErrorResponse1(out var b) ? Js(b) : null, ct,
            async t =>
            {
                var c = await FindCustomerAsync(reference, t);
                return (c != null, new CustomerResponse { Customer = c! });
            });
        return created.Customer;
    }

    // ---------- ownership ----------
    private async Task<MaxioSubscription> OwnedSubscriptionAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, "Subscription not found.");
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer?.Id == null) throw notFound;

        var mine = await _gw.RunAsync("ListCustomerSubscriptions",
            t => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: t), ct);
        if (!mine.Any(s => s.Subscription?.Id == subscriptionId)) throw notFound;

        var sub = (await ReadSubscriptionAsync(subscriptionId, ct));
        if (sub.Customer?.Id != customer.Id) throw notFound;
        return sub;
    }

    private async Task<MaxioSubscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await _gw.RunAsync("ReadSubscription",
            t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    // ---------- plans ----------
    private async Task<(List<MaxioProduct> Products, bool Truncated)> ListOfferedAsync(CancellationToken ct)
    {
        var all = new List<MaxioProduct>();
        for (var page = 1; page <= 25; page++)
        {
            var p = page;
            var batch = await _gw.RunAsync("ListProducts",
                t => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PerPage }, cancellationToken: t), ct);
            all.AddRange(batch.Select(b => b.Product).Where(x => x != null)!);
            if (batch.Count < PerPage) return (Offered(all), false);
        }
        return (Offered(all), true);
    }

    private static List<MaxioProduct> Offered(IEnumerable<MaxioProduct> all)
        => all.Where(p => p.ArchivedAt == null && p.RequireCreditCard != true).ToList();

    private static PlanDto ToPlan(MaxioProduct p)
    {
        int? brandId = null;
        string? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh != null && fh.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(fh[BrandFamilyPrefix.Length..], out var bid))
        {
            brandId = bid;
            brand = p.ProductFamily?.Name;
        }
        return new PlanDto(p.Id ?? 0, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m, p.Interval,
            p.IntervalUnit?.Value, brandId, brand);
    }

    public async Task<PlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ListOfferedAsync(ct);
        return new PlansResponse(products.Select(ToPlan).ToList(), truncated);
    }

    private async Task<MaxioProduct> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(422, "planHandle is required.");
        var (products, truncated) = await ListOfferedAsync(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null) return match;
        if (truncated) throw new BillingException(503, "The plan catalog could not be fully read; try again later.");
        throw new BillingException(422, $"Plan '{handle}' is not offered.");
    }

    // ---------- subscription view ----------
    private async Task<SubscriptionDto> ToDtoAsync(MaxioSubscription s, bool computePaid, CancellationToken ct)
    {
        bool? paid = null, complete = null;
        if (computePaid) (paid, complete) = await ComputePaidAsync(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Id, s.Product?.Handle, s.Product?.Name, paid, complete,
            s.BalanceInCents, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.PaymentCollectionMethod?.Value);
    }

    /// <summary>paid = nothing owed: no positive balance and no open/pending/processing invoice due amount.</summary>
    private async Task<(bool Paid, bool Complete)> ComputePaidAsync(MaxioSubscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return (false, true);
        var id = s.Id ?? 0;
        decimal due = 0;
        for (var page = 1; page <= 10; page++)
        {
            var p = page;
            var r = await _gw.RunAsync("ListInvoices",
                t => _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = id, Page = p, PerPage = PerPage }, cancellationToken: t), ct);
            foreach (var inv in r.Invoices)
            {
                if (inv.Status == InvoiceStatus.Open || inv.Status == InvoiceStatus.Pending || inv.Status == InvoiceStatus.Processing)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) due += d;
                    else return (false, false); // unreadable amount: never claim paid
                }
            }
            if (r.Invoices.Count < PerPage) return (due <= 0, true);
        }
        return (false, false);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal user, int id, CancellationToken ct)
        => await ToDtoAsync(await OwnedSubscriptionAsync(user, id, ct), true, ct);

    // ---------- subscribe ----------
    private async Task<CollectionMethod> CollectionMethodAsync(CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        return site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio:site", out Site? cached) && cached != null) return cached;
        var r = await _gw.RunAsync("ReadSite", t => _client.Sites.ReadSite(cancellationToken: t), ct);
        _cache.Set("maxio:site", r.Site, TimeSpan.FromMinutes(5));
        return r.Site;
    }

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedAsync(planHandle, ct);
        var customer = await EnsureCustomerAsync(user, ct);
        var method = await CollectionMethodAsync(ct);
        var customerReference = CustomerReference(user);

        await using var claim = await _claims.ClaimAsync($"subscribe:{customerReference}:{plan.Handle}", ct);
        var reference = "eshop-sub-" + Guid.NewGuid().ToString("N");
        var created = await _gw.RunAsync<SubscriptionResponse, CreateSubscriptionError>("CreateSubscription",
            t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    }
                }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
            async t =>
            {
                try
                {
                    var f = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t);
                    return (f.Subscription != null, f);
                }
                catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<FindSubscriptionError>)
                {
                    return (false, new SubscriptionResponse());
                }
            });
        var sub = created.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
        _logger.LogInformation("Subscribed customer {CustomerId} to {Plan} as subscription {SubscriptionId}", customer.Id, plan.Handle, sub.Id);
        return await ToDtoAsync(sub, true, ct);
    }

    // ---------- pause / resume ----------
    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(user, id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"Only an active subscription can be paused (it is {sub.State?.Value}).");
        var next = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt;
        if (next != null && next.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription can only be paused more than 24 hours before its next billing date.");

        await using var claim = await _claims.ClaimAsync($"sub:{id}", ct);
        var r = await _gw.RunAsync<SubscriptionResponse, PauseSubscriptionError>("PauseSubscription",
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
            t => SettleState(id, t, s => s.State == SubscriptionState.OnHold));
        return await ToDtoAsync(r.Subscription ?? sub, false, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused subscription can be resumed (it is {sub.State?.Value}).");

        await using var claim = await _claims.ClaimAsync($"sub:{id}", ct);
        var r = await _gw.RunAsync<SubscriptionResponse, ResumeSubscriptionError>("ResumeSubscription",
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
            t => SettleState(id, t, s => s.State != SubscriptionState.OnHold));
        return await ToDtoAsync(r.Subscription ?? sub, false, ct);
    }

    private async Task<(bool Found, SubscriptionResponse Value)> SettleState(int id, CancellationToken t, Func<MaxioSubscription, bool> landed)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return (r.Subscription != null && landed(r.Subscription), r);
    }

    // ---------- cancel / restart ----------
    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(user, id, ct);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already canceled.");

        await using var claim = await _claims.ClaimAsync($"sub:{id}", ct);
        var r = await _gw.RunAsync<SubscriptionResponse, CancelSubscriptionError>("CancelSubscription",
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            Cancel, ct,
            t => SettleState(id, t, s => s.State == SubscriptionState.Canceled));
        return await ToDtoAsync(r.Subscription ?? sub, false, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(user, id, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a canceled subscription can be restarted (it is {sub.State?.Value}).");

        await using var claim = await _claims.ClaimAsync($"sub:{id}", ct);
        return await ReactivateAsync(id, sub, ct);
    }

    private async Task<SubscriptionDto> ReactivateAsync(int id, MaxioSubscription fallback, CancellationToken ct)
    {
        var r = await _gw.RunAsync<SubscriptionResponse, ReactivateSubscriptionError>("ReactivateSubscription",
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                // Keep any balance the shopper owes; start a new period instead of resuming the old one.
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = false },
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
            t => SettleState(id, t, s => s.State != SubscriptionState.Canceled));
        return await ToDtoAsync(r.Subscription ?? fallback, false, ct);
    }

    // ---------- switch ----------
    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(user, id, ct);
        var plan = await RequireOfferedAsync(planHandle, ct);
        var samePlan = sub.Product?.Id == plan.Id;

        if (sub.State == SubscriptionState.Canceled)
        {
            await using var claim = await _claims.ClaimAsync($"sub:{id}", ct);
            if (!samePlan)
            {
                await _gw.RunAsync<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
                    t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
                    t => SettleState(id, t, s => s.Product?.Id == plan.Id));
            }
            return await ReactivateAsync(id, sub, ct);
        }

        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be switched; resume it or settle what is owed first.");
        if (samePlan)
            throw new BillingException(409, "The subscription is already on that plan.");

        await using (await _claims.ClaimAsync($"sub:{id}", ct))
        {
            var r = await _gw.RunAsync<SubscriptionResponse, MigrateSubscriptionProductError>("MigrateSubscriptionProduct",
                t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
                t => SettleState(id, t, s => s.Product?.Id == plan.Id));
            return await ToDtoAsync(r.Subscription ?? sub, false, ct);
        }
    }

    // ---------- usage ----------
    public async Task<UsageResponse> UsageAsync(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(422, "date is required as YYYY-MM-DD.");
        var sub = await OwnedSubscriptionAsync(user, id, ct);

        var comps = await _gw.RunAsync("ListSubscriptionComponents",
            t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt ?? DateTimeOffset.UtcNow).Offset;
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), offset);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), offset);

        var result = new List<UsageComponentDto>();
        foreach (var c in comps.Select(x => x.Component).Where(x => x?.ComponentId != null))
        {
            if (c!.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) continue;
            var componentId = c.ComponentId!.Value;
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= 25; page++)
            {
                var p = page;
                var batch = await _gw.RunAsync("ListUsages",
                    t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PerPage,
                    }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    total += QuantityOf(u);
                }
                if (batch.Count < PerPage) { truncated = false; break; }
            }
            result.Add(new UsageComponentDto(c.ComponentId, c.Name, c.Kind?.Value, c.UnitName, total, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- staff: plans ----------
    private static readonly Regex NonSlug = new("[^a-z0-9]+", RegexOptions.Compiled);

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(422, "name is required.");
        if (monthlyPrice == null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(422, "monthlyPrice must be zero or more with at most two decimals.");
        if (brandId == null) throw new BillingException(422, "brandId is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, ct);
        if (brand == null) throw new BillingException(422, $"Brand {brandId} is not in the catalog.");

        var slug = NonSlug.Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        if (slug.Length == 0) throw new BillingException(422, "name must contain letters or digits.");
        var handle = $"eshop-{brandId}-{slug}";

        var familyId = await EnsureBrandFamilyAsync(brand, ct);

        await using var claim = await _claims.ClaimAsync($"plan:{handle}", ct);
        if (await FindProductByHandleAsync(handle, ct) != null)
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

        var created = await _gw.RunAsync<ProductResponse, CreateProductError>("CreateProduct",
            t => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    }
                }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
            async t =>
            {
                var p = await FindProductByHandleAsync(handle, t);
                return (p != null, new ProductResponse { Product = p! });
            });
        return ToPlan(created.Product);
    }

    private async Task<MaxioProduct?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var r = await _gw.RunAsync("ReadProductByHandle",
                t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
            return r.Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureBrandFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BrandFamilyPrefix + brand.Id;
        async Task<int?> Lookup(CancellationToken t)
        {
            var list = await _gw.RunAsync("ListProductFamilies",
                tt => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: tt), t);
            return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
        }

        var id = await Lookup(ct);
        if (id != null) return id.Value;

        await using var claim = await _claims.ClaimAsync($"family:{brand.Id}", ct);
        id = await Lookup(ct);
        if (id != null) return id.Value;

        var created = await _gw.RunAsync<ProductFamilyResponse, CreateProductFamilyError>("CreateProductFamily",
            t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
            async t =>
            {
                var found = await Lookup(t);
                return (found != null, new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = found, Handle = handle } });
            });
        return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
    }

    // ---------- staff: currency price ----------
    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(422, "currency must be a three-letter code.");
        if (price == null || price < 0) throw new BillingException(422, "price must be zero or more.");
        var code = currency.Trim().ToUpperInvariant();

        var site = await GetSiteAsync(ct);
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the site's primary currency.");
        // When the site lists its non-primary currencies, the requested one must be among them; otherwise Maxio decides.
        if (site.NonPrimaryCurrencies is { Count: > 0 } && !site.NonPrimaryCurrencies.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{code} is not an enabled non-primary currency of this site.");

        MaxioProduct? product;
        try
        {
            var r = await _gw.RunAsync("ReadProduct",
                t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct);
            product = r.Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Plan not found.");
        }
        if (product == null || product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");

        await using var claim = await _claims.ClaimAsync($"currency:{planId}:{code}", ct);
        var existing = await ReadCurrencyPriceAsync(planId, pricePointId, code, ct);
        var target = (double)price.Value;

        if (existing?.Id != null)
        {
            await WriteCurrencyAsync<UpdateProductCurrencyPricesError>("UpdateProductCurrencyPrices", planId, pricePointId, code, price.Value, ct,
                t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = target }]
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorArrayMapResponse1(out var b) ? Js(b) : null);
        }
        else
        {
            await WriteCurrencyAsync<CreateProductCurrencyPricesError>("CreateProductCurrencyPrices", planId, pricePointId, code, price.Value, ct,
                t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice
                        {
                            Currency = code,
                            Price = (int)Math.Floor(price.Value),
                            Role = CurrencyPriceRole.Baseline,
                        }]
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorArrayMapResponse1(out var b) ? Js(b) : null);
        }

        // Read back: the create call takes a whole number, so set the exact value when it differs.
        var after = await ReadCurrencyPriceAsync(planId, pricePointId, code, ct);
        if (after?.Id != null && Math.Abs((after.Price ?? double.NaN) - target) > 0.0001)
        {
            await WriteCurrencyAsync<UpdateProductCurrencyPricesError>("UpdateProductCurrencyPrices", planId, pricePointId, code, price.Value, ct,
                t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = after.Id.Value, Price = target }]
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorArrayMapResponse1(out var b) ? Js(b) : null);
            after = await ReadCurrencyPriceAsync(planId, pricePointId, code, ct);
        }
        if (after?.Price == null || Math.Abs(after.Price.Value - target) > 0.0001)
            throw new BillingException(502, "The billing provider did not store the requested price.");
        return new CurrencyPriceDto(planId, code, (decimal)after.Price.Value);
    }

    private async Task WriteCurrencyAsync<TError>(string op, int planId, int pricePointId, string code, decimal price, CancellationToken ct,
        Func<CancellationToken, Task<CurrencyPricesResponse>> call, Func<TError, string?> describe) where TError : ApiError
    {
        await _gw.RunAsync(op, call, describe, ct, async t =>
        {
            var cp = await ReadCurrencyPriceAsync(planId, pricePointId, code, t, viaGateway: false);
            return (cp != null && Math.Abs((cp.Price ?? double.NaN) - (double)price) < 0.0001, new CurrencyPricesResponse { CurrencyPrices = [] });
        });
    }

    private async Task<CurrencyPrice?> ReadCurrencyPriceAsync(int planId, int pricePointId, string code, CancellationToken ct, bool viaGateway = true)
    {
        Task<ProductPricePointResponse> Read(CancellationToken t) => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: t);
        var r = viaGateway ? await _gw.RunAsync("ReadProductPricePoint", Read, ct) : await Read(ct);
        return r.PricePoint.CurrencyPrices?.FirstOrDefault(c =>
            string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && (c.Role == null || c.Role == CurrencyPriceRole.Baseline));
    }

    // ---------- staff: next billing date ----------
    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(422, "date is required as YYYY-MM-DD.");
        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"The next billing date can only be set on an active subscription (it is {sub.State?.Value}).");

        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt ?? DateTimeOffset.UtcNow).Offset;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(422, "The next billing date must be in the future.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        await using var claim = await _claims.ClaimAsync($"sub:{id}", ct);
        await _gw.RunAsync<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
            t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? Elr(b) : null, ct,
            t => SettleState(id, t, s => s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == day));

        var after = await ReadSubscriptionAsync(id, ct);
        return await ToDtoAsync(after, false, ct);
    }
}
