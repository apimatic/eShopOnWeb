using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingClaims;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (system of record). Every method that takes a user name receives
/// it from the JWT; the shopper never supplies a customer or owner.
/// </summary>
public class BillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;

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

    // ---------------------------------------------------------------- error boundary

    private static string Reasons(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : string.Empty;

    private static string? TypedReason(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                var text = raw.Error.ReadAsString();
                return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 300 ? text[..300] : text);
            case ApiException<CreateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var a) ? Reasons(a.Errors) : null;
            case ApiException<UpdateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var b) ? Reasons(b.Errors) : null;
            case ApiException<PauseSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var c) ? Reasons(c.Errors) : null;
            case ApiException<ResumeSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var d) ? Reasons(d.Errors) : null;
            case ApiException<ReactivateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var f) ? Reasons(f.Errors) : null;
            case ApiException<MigrateSubscriptionProductError> e:
                return e.Error.TryGetErrorListResponse1(out var g) ? Reasons(g.Errors) : null;
            case ApiException<CreateProductError> e:
                return e.Error.TryGetErrorListResponse1(out var h) ? Reasons(h.Errors) : null;
            case ApiException<CreateProductFamilyError> e:
                return e.Error.TryGetErrorListResponse1(out var i) ? Reasons(i.Errors) : null;
            case ApiException<CreateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var j) && j.Errors is not null
                    ? string.Join("; ", j.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null;
            default:
                return null;
        }
    }

    /// <summary>Runs one SDK call and translates every SDK failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Call<T>(Func<Task<T>> operation, string what)
    {
        try
        {
            return await operation();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = TypedReason(ex);
            _logger.LogWarning("Maxio call '{What}' answered HTTP {Status}", what, status);
            if (status == 404)
                throw new BillingException(404, $"Billing system: {what} not found.", ex);
            if (status is 401 or 403)
                throw new BillingException(502, "The billing system rejected this application's credentials.", ex);
            if (status == 429)
                throw new BillingException(503, "The billing system is busy; try again shortly.", ex);
            if (status is >= 400 and < 500)
                throw new BillingException(status, $"The billing system refused {what}" + (string.IsNullOrEmpty(reason) ? $" (HTTP {status})." : $": {reason}"), ex);
            throw new BillingException(502, "The billing system failed to answer correctly.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing system credentials are not usable.", ex);
        }
    }

    /// <summary>
    /// A write whose connection can fail after Maxio acted: settle the outcome with <paramref name="confirm"/>
    /// (a re-read) instead of reporting a failure. Returns null when the write is confirmed done.
    /// </summary>
    private async Task<T?> Write<T>(Func<Task<T>> operation, Func<Task<bool>> confirm, string what) where T : class
    {
        try
        {
            return await Call(operation, what);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            bool done;
            try { done = await confirm(); }
            catch (BillingException)
            {
                throw new BillingException(502, $"The outcome of {what} could not be confirmed; check before retrying.", ex, outcomeUnknown: true);
            }
            if (done) return null;
            throw new BillingException(502, $"{what} did not complete (the billing system could not be reached); retry.", ex);
        }
    }

    // ---------------------------------------------------------------- plans

    private record OfferedPlan(Product Product, string Brand);

    /// <summary>
    /// The plans this application offers: not archived, no card required, in a Maxio product family
    /// named after one of the shop's catalog brands.
    /// </summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated)> GetOfferedPlansAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var plans = new List<OfferedPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var items = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct), "listing plans");
            foreach (var item in items)
            {
                var p = item.Product;
                var family = p?.ProductFamily?.Name;
                if (p is null || p.Handle is null || p.Id is null || p.ArchivedAt is not null || p.RequireCreditCard == true || family is null)
                    continue;
                var brand = brands.FirstOrDefault(b => string.Equals(b, family, StringComparison.OrdinalIgnoreCase));
                if (brand is not null)
                    plans.Add(new OfferedPlan(p, brand));
            }
            if (items.Count < PerPage) break;
        }
        return (plans, truncated);
    }

    private static PlanDto ToDto(OfferedPlan o) => new(
        o.Product.Id!.Value, o.Product.Handle!, o.Product.Name ?? o.Product.Handle!,
        (o.Product.PriceInCents ?? 0) / 100m, o.Product.Interval ?? 1,
        o.Product.IntervalUnit?.Value ?? "month", o.Brand);

    public async Task<PlanListResponse> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await GetOfferedPlansAsync(ct);
        return new PlanListResponse(plans.Select(ToDto).ToList(), truncated);
    }

    private async Task<OfferedPlan> RequireOfferedHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await GetOfferedPlansAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
    }

    // ---------------------------------------------------------------- customer

    private async Task<int?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct), "the customer");
            return r.Customer?.Id;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var local = await _db.MaxioCustomerClaims.FindAsync(new object[] { userName }, ct);
        if (local?.MaxioCustomerId is int known) return known;

        var existing = await FindCustomerAsync(userName, ct);
        if (existing is null)
        {
            // claim first, then create
            if (local is null)
            {
                local = new MaxioCustomerClaim { UserName = userName };
                _db.MaxioCustomerClaims.Add(local);
                try { await _db.SaveChangesAsync(ct); }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
                {
                    _db.Entry(local).State = EntityState.Detached;
                    // the other caller is creating it: use what exists
                    existing = await FindCustomerAsync(userName, ct)
                        ?? throw new BillingException(409, "Your billing account is being created; retry shortly.");
                    return existing.Value;
                }
            }

            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? (userName.Contains('@') ? userName : null)
                ?? throw new BillingException(409, "No email address is on record for this account.");
            var first = email.Split('@')[0];
            var created = await Write(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = userName }
                    }
                }, cancellationToken: ct),
                async () => (existing = await FindCustomerAsync(userName, ct)) is not null,
                "creating the billing customer");
            existing = created?.Customer?.Id ?? existing;
            if (existing is null)
                throw new BillingException(502, "The billing system did not return the new customer.");
        }

        if (local is null)
        {
            local = new MaxioCustomerClaim { UserName = userName };
            _db.MaxioCustomerClaims.Add(local);
        }
        local.MaxioCustomerId = existing;
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException) { _db.ChangeTracker.Clear(); }
        return existing.Value;
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> ReadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct), "the subscription")).Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            sub = null;
        }
        // Same answer as an unknown id, so ids cannot be probed.
        if (sub is null || !string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value, s.CurrentPeriodEndsAt);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
        => ToDto(await ReadOwnedAsync(userName, subscriptionId, ct));

    private async Task ReleaseAsync<T>(T claim) where T : class
    {
        var entry = _db.Entry(claim);
        if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
        else _db.Remove(claim);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException) { _db.ChangeTracker.Clear(); }
    }

    private async Task<SubscriptionClaim> ClaimAsync(string userName, string handle)
    {
        var claim = new SubscriptionClaim { UserName = userName, PlanHandle = handle, MaxioReference = $"eshop-{Guid.NewGuid():N}" };
        _db.SubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "You already have a subscription to that plan.", ex);
        }
        return claim;
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedHandleAsync(planHandle, ct);
        var handle = plan.Product.Handle!;
        var claim = await ClaimAsync(userName, handle);
        try
        {
            var customerId = await EnsureCustomerAsync(userName, ct);
            var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct), "reading the site")).Site;
            // No card details: invoice-style collection (relationship invoicing sites use remittance).
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var created = await Write(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = claim.MaxioReference
                        }
                    }
                }, cancellationToken: ct),
                async () => (await FindByReferenceAsync(claim.MaxioReference, ct)) is not null,
                "subscribing");
            var sub = created?.Subscription ?? await FindByReferenceAsync(claim.MaxioReference, ct)
                ?? throw new BillingException(502, "The billing system did not return the subscription.");
            claim.MaxioSubscriptionId = sub.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToDto(sub);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            // The provider refused (or was never reached): free the claim so the shopper can try again.
            await ReleaseAsync(claim);
            throw;
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), "the subscription")).Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<SubscriptionDto> StateChangeAsync(string userName, int id, Func<Task<SubscriptionResponse>> action,
        Func<SubscriptionState?, bool> wanted, string what, CancellationToken ct)
    {
        await ReadOwnedAsync(userName, id, ct);
        var resp = await Write(action, async () => wanted((await ReadOwnedAsync(userName, id, ct)).State), what);
        var sub = resp?.Subscription ?? await ReadOwnedAsync(userName, id, ct);
        return ToDto(sub);
    }

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) =>
        StateChangeAsync(userName, id, () => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            s => s == SubscriptionState.OnHold || s == SubscriptionState.Paused, "pausing the subscription", ct);

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) =>
        StateChangeAsync(userName, id, () => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            s => s != SubscriptionState.OnHold && s != SubscriptionState.Paused, "resuming the subscription", ct);

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) =>
        StateChangeAsync(userName, id, () => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            s => s == SubscriptionState.Canceled, "cancelling the subscription", ct);

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) =>
        StateChangeAsync(userName, id, () => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
            s => s != SubscriptionState.Canceled, "restarting the subscription", ct);

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedHandleAsync(planHandle, ct);
        var target = plan.Product.Handle!;
        var current = await ReadOwnedAsync(userName, id, ct);
        var oldHandle = current.Product?.Handle;
        if (string.Equals(oldHandle, target, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        var claim = await ClaimAsync(userName, target);
        try
        {
            async Task<bool> OnTarget() => string.Equals((await ReadOwnedAsync(userName, id, ct)).Product?.Handle, target, StringComparison.Ordinal);

            if (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing)
            {
                await Write(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = target }
                    }
                }, cancellationToken: ct), OnTarget, "switching plan");
            }
            else
            {
                // Migration is refused for other states (cancelled, on hold, ...): change the product in place, immediately.
                await Write(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription
                        {
                            ProductHandle = target,
                            NextProductId = current.NextProductId is null ? null : ""
                        }
                    }
                }, cancellationToken: ct), OnTarget, "switching plan");
            }

            var after = await ReadOwnedAsync(userName, id, ct);
            if (!string.Equals(after.Product?.Handle, target, StringComparison.Ordinal))
                throw new BillingException(502, "The billing system did not move the subscription to the new plan.");

            claim.MaxioSubscriptionId = id;
            if (oldHandle is not null)
            {
                var old = await _db.SubscriptionClaims.FindAsync(new object[] { userName, oldHandle }, ct);
                if (old is not null) _db.SubscriptionClaims.Remove(old);
            }
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToDto(after);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> GetUsageAsync(string userName, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted yyyy-MM-dd.");
        await ReadOwnedAsync(userName, id, ct);

        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct), "the subscription components");
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var from = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        var complete = true;
        foreach (var c in metered)
        {
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { complete = false; break; }
                var pageNo = page;
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = from,
                    UntilDate = until,
                    Page = pageNo,
                    PerPage = PerPage
                }, cancellationToken: ct), "the usage");
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // the day is read off the timestamp as Maxio returned it (site offset)
                    if (u?.CreatedAt is null || u.CreatedAt.Value.Date != day.Date) continue;
                    total += ParseQuantity(u.Quantity);
                }
                if (usages.Count < PerPage) break;
            }
            result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName, total));
        }
        return new UsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(r => r.Total), complete, result);
    }

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "The billing system returned a usage quantity in an unknown shape.");
    }

    // ---------------------------------------------------------------- staff

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null || request.MonthlyPrice < 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most 2 decimals.");
        if (request.BrandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(request.BrandId.Value, ct)
            ?? throw new BillingException(422, $"Brand {request.BrandId} is not a brand in the catalog.");

        var name = request.Name.Trim();
        var claim = new PlanClaim
        {
            CatalogBrandId = brand.Id,
            NormalizedName = name.ToUpperInvariant(),
            Handle = $"{Slug(name)}-{Guid.NewGuid():N}"
        };
        _db.PlanClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "A plan with this name already exists for the brand.", ex);
        }

        try
        {
            var familyId = await EnsureFamilyAsync(brand.Brand, ct);
            var cents = (long)(request.MonthlyPrice.Value * 100m);
            var created = await Write(() => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = name,
                        Handle = claim.Handle,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct), async () => await ProductByHandleAsync(claim.Handle, ct) is not null, "creating the plan");
            var product = created?.Product ?? await ProductByHandleAsync(claim.Handle, ct)
                ?? throw new BillingException(502, "The billing system did not return the plan.");
            claim.MaxioProductId = product.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return new PlanDto(product.Id ?? 0, product.Handle ?? claim.Handle, product.Name ?? name,
                (product.PriceInCents ?? cents) / 100m, 1, "month", brand.Brand);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    private static string Slug(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var s = new string(chars).Trim('-');
        return s.Length == 0 ? "plan" : (s.Length > 20 ? s[..20] : s);
    }

    private async Task<Product?> ProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct), "the plan")).Product;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Brand = Maxio product family named after the catalog brand; created on first use.</summary>
    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct), "product families");
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Id is not null && f.ArchivedAt is null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        if (await Find() is int id) return id;
        var created = await Write(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
        {
            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
        }, cancellationToken: ct), async () => await Find() is not null, "creating the brand's product family");
        return created?.ProductFamily?.Id ?? await Find() ?? throw new BillingException(502, "The billing system did not return the product family.");
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
        if (request.Price is null || request.Price < 0 || decimal.Truncate(request.Price.Value) != request.Price || request.Price > int.MaxValue)
            throw new BillingException(400, "price must be a non-negative whole number.");
        var (plans, _) = await GetOfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId)?.Product
            ?? throw new BillingException(404, $"Plan {planId} not found.");
        if (plan.DefaultProductPricePointId is null)
            throw new BillingException(409, "The plan has no default price point.");
        if (plan.TrialPriceInCents is not null || plan.InitialChargeInCents is not null)
            throw new BillingException(409, "The plan has trial or initial charges; pricing it in another currency is not supported here.");

        var currency = request.Currency.Trim().ToUpperInvariant();
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct), "reading the site")).Site;
        var legal = (site.NonPrimaryCurrencies ?? new List<string>()).Select(c => c.ToUpperInvariant()).ToList();
        if (!legal.Contains(currency))
            throw new BillingException(400, $"Currency '{currency}' is not enabled for pricing; enabled: {(legal.Count == 0 ? "none" : string.Join(", ", legal))}.");

        var claim = new CurrencyPriceClaim { PlanId = planId, Currency = currency };
        _db.CurrencyPriceClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "That currency is already priced for this plan.", ex);
        }

        var pricePointId = plan.DefaultProductPricePointId.Value;
        async Task<CurrencyPrice?> Read()
        {
            var pp = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct), "the price point");
            return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }
        try
        {
            var created = await Write(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice { Currency = currency, Price = (int)request.Price.Value, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: ct), async () => await Read() is not null, "pricing the plan");
            var price = created?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                ?? await Read() ?? throw new BillingException(502, "The billing system did not return the currency price.");
            return new CurrencyPriceDto(planId, currency, (decimal)(price.Price ?? (double)request.Price.Value), price.FormattedPrice);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted yyyy-MM-dd (a real calendar date).");
        if (day.Date < DateTime.UtcNow.Date)
            throw new BillingException(422, "The next billing date cannot be in the past.");

        async Task<Subscription> Read() => (await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), "the subscription")).Subscription
            ?? throw new BillingException(404, "Subscription not found.");

        var state = (await Read()).State;
        if (state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.OnHold ||
            state == SubscriptionState.Paused || state == SubscriptionState.FailedToCreate || state == SubscriptionState.AwaitingSignup)
            throw new BillingException(409, $"A subscription in state '{state?.Value}' is not billed, so it has no next billing date to set.");

        var at = new DateTimeOffset(day.Date.AddHours(12), TimeSpan.Zero);
        async Task<bool> Matches() => (await Read()).CurrentPeriodEndsAt?.Date == day.Date;

        var updated = await Write(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
        }, cancellationToken: ct), Matches, "setting the next billing date");

        if (updated?.Subscription?.CurrentPeriodEndsAt?.Date != day.Date && !await Matches())
            throw new BillingException(502, "The billing system did not apply the requested billing date.");
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
}
