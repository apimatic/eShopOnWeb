using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record BrandDto(int Id, string Name);

public record PlanDto(int Id, string Handle, string Name, long? PriceInCents, int? Interval, string? IntervalUnit, BrandDto? Brand);

public record PlanListResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    int? PlanId,
    string? PlanHandle,
    string? PlanName,
    long? BalanceInCents,
    bool? Paid,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(
    int ComponentId,
    string? Handle,
    string? Name,
    string? UnitName,
    decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages,
    bool Truncated);

public record DailyUsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, int Price);

/// <summary>
/// All Maxio-backed behaviour. Maxio is the system of record; the app only keeps
/// the user-to-customer link, plan brands and the claims that stop duplicates.
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    // Writes are never re-sent by the SDK (a re-sent PUT/DELETE that already succeeded answers 422).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient maxio, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    /// <summary>Plans a shopper can subscribe to: active products that do not demand a card.</summary>
    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ReadOfferedProductsAsync(ct);
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, ct);
        var links = await _db.PlanBrands.AsNoTracking().ToListAsync(ct);

        var plans = products.Select(p => ToPlan(p, links, brands)).ToList();
        return new PlanListResult(plans, truncated);
    }

    private async Task<(List<Product> Products, bool Truncated)> ReadOfferedProductsAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await Call(c => _maxio.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: c), ct);
            result.AddRange(batch.Select(b => b.Product).Where(IsOffered));
            if (batch.Count < PageSize) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return (result, truncated);
    }

    private static bool IsOffered(Product p) =>
        p.ArchivedAt == null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle) && p.Id != null;

    private static PlanDto ToPlan(Product p, List<PlanBrand> links, Dictionary<int, Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand> brands)
    {
        var link = links.FirstOrDefault(l => l.MaxioProductId == p.Id || string.Equals(l.Handle, p.Handle, StringComparison.OrdinalIgnoreCase));
        BrandDto? brand = null;
        if (link != null && brands.TryGetValue(link.CatalogBrandId, out var b))
            brand = new BrandDto(b.Id, b.Brand);
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents, p.Interval, p.IntervalUnit?.Value, brand);
    }

    /// <summary>The handle must be one the app offers (the plans list), not merely one Maxio knows.</summary>
    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var (products, truncated) = await ReadOfferedProductsAsync(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;
        if (truncated)
            throw new BillingException(503, "The plan list is too large to check the plan handle; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not available for subscription.");
    }

    // ---------------------------------------------------------- subscribing

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var handle = plan.Handle!;

        var site = await Call(c => _maxio.Sites.ReadSite(cancellationToken: c), ct);
        var method = site.Site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            _ => throw new BillingException(502, "The billing site's invoicing mode is unknown; cannot subscribe without card details.")
        };

        var customerId = await EnsureCustomerAsync(userName, ct);
        var claim = await ClaimSubscriptionAsync(userName, handle, ct);

        try
        {
            var response = await Write(
                c => _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = claim.ClaimId.ToString()
                        }
                    }
                }, NoRetry, c),
                async c => await NullOn404(() => Call(x => _maxio.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = claim.ClaimId.ToString() }, cancellationToken: x), c)),
                ct);

            var sub = response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            claim.MaxioSubscriptionId = sub.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToDto(sub, null);
        }
        catch (BillingException ex) when (!ex.Unresolved)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    private async Task<SubscriptionClaim> ClaimSubscriptionAsync(string userName, string handle, CancellationToken ct)
    {
        var existing = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.UserName == userName && c.PlanHandle == handle, ct);
        if (existing != null)
        {
            if (existing.MaxioSubscriptionId == null)
            {
                // An earlier attempt never recorded its result: settle it from Maxio by its reference.
                var found = await NullOn404(() => Call(c => _maxio.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = existing.ClaimId.ToString() }, cancellationToken: c), ct));
                if (found?.Subscription?.Id != null)
                {
                    existing.MaxioSubscriptionId = found.Subscription.Id;
                    await _db.SaveChangesAsync(ct);
                }
                else if (DateTimeOffset.UtcNow - existing.CreatedAt > StaleClaim)
                {
                    _db.SubscriptionClaims.Remove(existing);
                    await _db.SaveChangesAsync(ct);
                    existing = null;
                }
            }
            if (existing != null)
                throw new BillingException(409, existing.MaxioSubscriptionId != null
                    ? $"You already have a subscription to plan '{handle}' (id {existing.MaxioSubscriptionId}); restart or switch it instead."
                    : $"A subscription to plan '{handle}' is already being set up.");
        }

        var claim = new SubscriptionClaim
        {
            UserName = userName,
            PlanHandle = handle,
            ClaimId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.SubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"A subscription to plan '{handle}' is already being set up or exists.");
        }
        return claim;
    }

    /// <summary>
    /// The store refusing a second claim for the same key: SQL Server surfaces a DbUpdateException,
    /// the in-memory provider a raw duplicate-key exception.
    /// </summary>
    private static bool IsClaimConflict(Exception ex) =>
        ex is DbUpdateException or ArgumentException or InvalidOperationException;

    private async Task ReleaseAsync(object claim)
    {
        try
        {
            _db.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release a billing claim");
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserName == userName, ct);
        if (link?.MaxioCustomerId != null) return link.MaxioCustomerId.Value;

        if (link == null)
        {
            link = new MaxioCustomerLink { UserName = userName, CreatedAt = DateTimeOffset.UtcNow };
            _db.MaxioCustomerLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsClaimConflict(ex))
            {
                _db.Entry(link).State = EntityState.Detached;
                // Someone else claimed it; use their result when it is already there.
                var other = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
                if (other?.MaxioCustomerId != null) return other.MaxioCustomerId.Value;
                throw new BillingException(409, "Your billing account is being set up; try again in a moment.");
            }
        }

        // A customer may already exist at Maxio under this reference (an earlier unknown outcome).
        var existing = await NullOn404(() => Call(c => _maxio.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: c), ct));
        var id = existing?.Customer.Id;
        if (id == null)
        {
            var user = await _users.FindByNameAsync(userName);
            if (user == null || string.IsNullOrWhiteSpace(user.Email))
            {
                await ReleaseAsync(link);
                throw new BillingException(422, "Your account has no e-mail address, which billing requires.");
            }
            try
            {
                var created = await Write(
                    c => _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = userName,
                                LastName = userName,
                                Email = user.Email,
                                Reference = userName
                            }
                        }
                    }, NoRetry, c),
                    async c => await NullOn404(() => Call(x => _maxio.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: x), c)),
                    ct);
                id = created.Customer.Id;
            }
            catch (BillingException ex) when (!ex.Unresolved)
            {
                await ReleaseAsync(link);
                throw;
            }
        }
        if (id == null) throw new BillingException(502, "Maxio returned a customer without an id.");

        link.MaxioCustomerId = id;
        await _db.SaveChangesAsync(CancellationToken.None);
        return id.Value;
    }

    // ------------------------------------------------------- reading a subscription

    /// <summary>Reads a subscription and makes sure it belongs to the caller (anything else is a 404).</summary>
    private async Task<Subscription> ReadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
        var notFound = new BillingException(404, $"Subscription {subscriptionId} was not found.");
        if (link?.MaxioCustomerId == null) throw notFound;

        SubscriptionResponse response;
        try
        {
            response = await Call(c => _maxio.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c), ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw notFound;
        }
        var sub = response.Subscription;
        if (sub?.Customer?.Id != link.MaxioCustomerId) throw notFound;
        return sub;
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadOwnedAsync(userName, subscriptionId, ct);
        return ToDto(sub, await IsPaidAsync(sub, ct));
    }

    /// <summary>Paid = nothing is owed: no outstanding balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is > 0) return false;

        for (var page = 1; ; page++)
        {
            var response = await Call(c => _maxio.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Page = page,
                PerPage = PageSize
            }, cancellationToken: c), ct);

            foreach (var invoice in response.Invoices)
            {
                var owing = invoice.Status == InvoiceStatus.Open || invoice.Status == InvoiceStatus.Pending
                            || invoice.Status == InvoiceStatus.Processing;
                if (!owing) continue;
                if (!decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0)
                    return false; // an unreadable amount is not proof that nothing is owed
            }

            if (response.Invoices.Count < PageSize) break;
            if (page >= MaxPages)
                throw new BillingException(502, "The subscription has too many invoices to confirm that nothing is owed.");
        }
        return true;
    }

    // ----------------------------------------------------- pause / resume / cancel / restart

    public async Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwnedAsync(userName, id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {sub.State} cannot be paused; only active or trialing ones can.");

        var response = await Write(
            c => _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, c),
            async c => StateMatches(await ReadStateAsync(id, c), s => s == SubscriptionState.OnHold),
            ct);
        return ToDto(response.Subscription ?? sub, null);
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwnedAsync(userName, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused (on hold) subscription can be resumed; this one is {sub.State}.");

        var response = await Write(
            c => _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, c),
            async c => StateMatches(await ReadStateAsync(id, c), s => s != SubscriptionState.OnHold),
            ct);
        return ToDto(response.Subscription ?? sub, null);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwnedAsync(userName, id, ct);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already canceled.");

        var response = await Write(
            c => _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, c),
            async c => StateMatches(await ReadStateAsync(id, c), s => s == SubscriptionState.Canceled),
            ct);
        return ToDto(response.Subscription ?? sub, null);
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwnedAsync(userName, id, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a canceled subscription can be restarted; this one is {sub.State}.");

        var response = await Write(
            c => _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, c),
            async c => StateMatches(await ReadStateAsync(id, c), s => s != SubscriptionState.Canceled),
            ct);
        return ToDto(response.Subscription ?? sub, null);
    }

    private async Task<SubscriptionResponse> ReadStateAsync(int id, CancellationToken ct) =>
        await Call(c => _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct);

    private static SubscriptionResponse? StateMatches(SubscriptionResponse current, Func<SubscriptionState?, bool> expected) =>
        expected(current.Subscription?.State) ? current : null;

    // ----------------------------------------------------------------- switch plan

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var handle = plan.Handle!;
        var sub = await ReadOwnedAsync(userName, id, ct);

        if (string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"The subscription is already on plan '{handle}'.");

        Func<SubscriptionResponse, bool> onNewPlan = r =>
            string.Equals(r.Subscription?.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase);

        SubscriptionResponse response;
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
        {
            // Migration is refused for ended subscriptions; changing the product keeps it ended on the new plan.
            response = await Write(
                c => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                }, NoRetry, c),
                async c => { var r = await ReadStateAsync(id, c); return onNewPlan(r) ? r : null; },
                ct);
        }
        else
        {
            response = await Write(
                c => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle }
                    }
                }, NoRetry, c),
                async c => { var r = await ReadStateAsync(id, c); return onNewPlan(r) ? r : null; },
                ct);
        }
        return ToDto(response.Subscription ?? sub, null);
    }

    // ----------------------------------------------------------------------- usage

    public async Task<DailyUsageDto> GetUsageAsync(string userName, int id, string? dateText, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The 'date' query parameter is required and must look like YYYY-MM-DD.");

        var sub = await ReadOwnedAsync(userName, id, ct);

        var components = await Call(c => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), ct);

        // The usage day is read in the site's time zone; the subscription's own timestamps carry it.
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.Date, offset);
        var until = since.AddDays(1);

        var result = new List<ComponentUsageDto>();
        foreach (var component in components.Select(c => c.Component)
                     .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = component!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            var truncated = false;
            decimal total = 0;

            for (var page = 1; ; page++)
            {
                var batch = await Call(c => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: c), ct);

                foreach (var u in batch.Select(b => b.Usage))
                {
                    // Keep only usage recorded on the requested day.
                    if (u.CreatedAt == null || u.CreatedAt.Value.ToOffset(offset).Date != day.Date) continue;
                    string? quantityText = null;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetInt(out var qi)) { quantityText = qi.ToString(CultureInfo.InvariantCulture); total += qi; }
                        else if (u.Quantity.TryGetString(out var qs))
                        {
                            quantityText = qs;
                            if (decimal.TryParse(qs, NumberStyles.Float, CultureInfo.InvariantCulture, out var qd)) total += qd;
                        }
                    }
                    entries.Add(new UsageEntryDto(u.Id, quantityText, u.Memo, u.CreatedAt));
                }

                if (batch.Count < PageSize) break;
                if (page >= MaxPages) { truncated = true; break; }
            }

            result.Add(new ComponentUsageDto(componentId, component.ComponentHandle, component.Name, component.UnitName, total, entries, truncated));
        }
        return new DailyUsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    // ------------------------------------------------------------------ staff: plans

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? price, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (price == null || price < 0) throw new BillingException(400, "A monthly price of zero or more is required.");
        if (brandId == null) throw new BillingException(400, "A brand is required.");

        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId, ct);
        if (brand == null) throw new BillingException(400, $"Brand {brandId} is not one of the catalog brands.");

        var handle = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        var cents = decimal.Round(price.Value * 100m, 0, MidpointRounding.AwayFromZero);

        var families = await Call(c => _maxio.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c), ct);
        var family = families.Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null)
            .OrderBy(f => f!.Id).FirstOrDefault();
        if (family == null) throw new BillingException(409, "The billing site has no product family to hold a new plan.");

        var claim = new PlanBrand { Handle = handle, CatalogBrandId = brand.Id, CreatedAt = DateTimeOffset.UtcNow };
        _db.PlanBrands.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"A plan named '{name.Trim()}' (handle '{handle}') already exists.");
        }

        try
        {
            var created = await Write(
                c => _maxio.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, NoRetry, c),
                async c => await NullOn404(() => Call(x => _maxio.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), c)),
                ct);

            claim.MaxioProductId = created.Product.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToPlan(created.Product, new List<PlanBrand> { claim },
                new Dictionary<int, Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand> { [brand.Id] = brand });
        }
        catch (BillingException ex) when (!ex.Unresolved)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        if (price == null || price < 0) throw new BillingException(400, "A price of zero or more is required.");
        if (price != decimal.Truncate(price.Value) || price > int.MaxValue)
            throw new BillingException(400, "Maxio accepts currency prices only as whole currency units.");
        var code = currency.Trim().ToUpperInvariant();

        var product = await NullOn404(() => Call(c => _maxio.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: c), ct));
        if (product == null) throw new BillingException(404, $"Plan {planId} was not found.");
        if (product.Product.ArchivedAt != null) throw new BillingException(409, $"Plan {planId} is archived.");
        var pricePointId = product.Product.DefaultProductPricePointId
                           ?? throw new BillingException(422, $"Plan {planId} has no default price point to price.");

        var site = await Call(c => _maxio.Sites.ReadSite(cancellationToken: c), ct);
        if (string.Equals(site.Site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the site's main currency; the plan is already priced in it.");
        // Whether the currency is enabled on the site is Maxio's call: its refusal is passed back as a 4xx reason.

        var claim = new PlanCurrencyPrice
        {
            MaxioProductId = planId,
            Currency = code,
            Price = (int)price.Value,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.PlanCurrencyPrices.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"Plan {planId} already has a {code} price.");
        }

        try
        {
            await Write(
                async c =>
                {
                    await _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                            ]
                        }
                    }, NoRetry, c);
                    return "created";
                },
                async c =>
                {
                    var read = await Call(x => _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        PricePointId = PricePointIdModel.Int(pricePointId),
                        CurrencyPrices = true
                    }, cancellationToken: x), c);
                    return read.PricePoint.CurrencyPrices?.Any(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase)) == true
                        ? "created" : null;
                },
                ct);
            return new CurrencyPriceDto(planId, code, (int)price.Value);
        }
        catch (BillingException ex) when (!ex.Unresolved)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    // ------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "'date' is required and must look like YYYY-MM-DD.");

        var current = await NullOn404(() => ReadStateAsync(id, ct));
        var sub = current?.Subscription ?? throw new BillingException(404, $"Subscription {id} was not found.");
        if (sub.State != SubscriptionState.Active)
            throw new BillingException(409, $"A {sub.State} subscription is not billed on a schedule; only active subscriptions can be given a next billing date.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= today)
            throw new BillingException(422, "The next billing date must be in the future.");

        // Midday at the site's offset keeps the date stable whichever way the time zone rounds.
        var at = new DateTimeOffset(day.Date.AddHours(12), offset);

        var response = await Write(
            c => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, NoRetry, c),
            async c =>
            {
                var r = await ReadStateAsync(id, c);
                return r.Subscription?.CurrentPeriodEndsAt?.ToOffset(offset).Date == day.Date ? r : null;
            },
            ct);
        return ToDto(response.Subscription ?? sub, null);
    }

    // ------------------------------------------------------------------ plumbing

    private static SubscriptionDto ToDto(Subscription s, bool? paid) =>
        new(s.Id ?? 0, s.State?.Value, s.Product?.Id, s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents, paid, s.CurrentPeriodEndsAt, s.NextAssessmentAt);

    /// <summary>Runs one Maxio call inside the whole-call budget and translates SDK failures.</summary>
    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider took too long to answer.") { OutcomeUnknown = true };
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio answered {Status} with a body that could not be read", status);
            if (status is >= 200 and < 300)
                throw new BillingException(502, "The billing provider's answer could not be read.", ex) { OutcomeUnknown = true };
            throw Map(status, $"The billing provider refused the request (HTTP {status}).", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Describe(ex);
            _logger.LogWarning("Maxio {Method} {Status}: {Reason}", ex.Method, status, reason);
            throw Map(status, reason, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing provider did not answer in time.", ex) { OutcomeUnknown = true };
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio could not be reached");
            throw new BillingException(503, "The billing provider could not be reached.", ex) { OutcomeUnknown = true };
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static BillingException Map(int status, string reason, Exception inner) => status switch
    {
        401 or 403 => new BillingException(502, "The billing provider is unavailable.", inner),
        429 => new BillingException(503, "The billing provider is busy; try again shortly.", inner),
        >= 400 and < 500 => new BillingException(status, reason, inner),
        _ => new BillingException(502, "The billing provider failed to process the request.", inner)
    };

    private static string Describe(ApiException ex)
    {
        static string Join(ErrorListResponse1 l) => string.Join("; ", l.Errors);
        static string JoinMap(ErrorArrayMapResponse1 m) =>
            string.Join("; ", (m.Errors ?? new Dictionary<string, System.Text.Json.JsonElement>()).Select(kv =>
                kv.Key + ": " + (kv.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? string.Join(", ", kv.Value.EnumerateArray().Select(x => x.ToString()).Distinct())
                    : kv.Value.ToString())));
        static string Raw(RawError r)
        {
            var text = r.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? $"HTTP {(int)r.StatusCode}" : Truncate(text);
        }
        static string Truncate(string t) => t.Length > 300 ? t[..300] : t;

        try
        {
            return ex switch
            {
                ApiException<RawError> e => Raw(e.Error),
                ApiException<CreateSubscriptionError> e => e.Error.Match(Join, Raw),
                ApiException<UpdateSubscriptionError> e => e.Error.Match(Join, Raw),
                ApiException<PauseSubscriptionError> e => e.Error.Match(Join, Raw),
                ApiException<ResumeSubscriptionError> e => e.Error.Match(Join, Raw),
                ApiException<ReactivateSubscriptionError> e => e.Error.Match(Join, Raw),
                ApiException<MigrateSubscriptionProductError> e => e.Error.Match(Join, Raw),
                ApiException<CreateProductError> e => e.Error.Match(Join, Raw),
                ApiException<CreateProductCurrencyPricesError> e => e.Error.Match(JoinMap, Raw),
                _ => $"The billing provider refused the request (HTTP {(int)ex.StatusCode})."
            };
        }
        catch (Exception)
        {
            return $"The billing provider refused the request (HTTP {(int)ex.StatusCode}).";
        }
    }

    /// <summary>
    /// A write. If its outcome is unknown (timeout, dropped connection, unreadable 2xx), re-read Maxio to
    /// see whether the change landed; <paramref name="reread"/> returns the result when it did, else null.
    /// </summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> write, Func<CancellationToken, Task<T?>> reread, CancellationToken ct)
        where T : class
    {
        try
        {
            return await Call(write, ct);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            T? found;
            try
            {
                using var settle = new CancellationTokenSource(CallBudget);
                found = await reread(settle.Token);
            }
            catch (Exception inner)
            {
                _logger.LogError(inner, "Could not settle an unknown write outcome");
                throw new BillingException(504, "The billing provider did not answer, and whether the change was applied could not be confirmed.", ex)
                { Unresolved = true };
            }
            if (found != null) return found;
            throw new BillingException(504, "The billing provider did not answer; it was checked and the change was not applied.", ex);
        }
    }

    private static async Task<T?> NullOn404<T>(Func<Task<T>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }
}
