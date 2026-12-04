using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using RCustomers = MaxioAdvancedBilling.Requests.Customers;
using RInvoices = MaxioAdvancedBilling.Requests.Invoices;
using RProductFamilies = MaxioAdvancedBilling.Requests.ProductFamilies;
using RPricePoints = MaxioAdvancedBilling.Requests.ProductPricePoints;
using RProducts = MaxioAdvancedBilling.Requests.Products;
using RSubComponents = MaxioAdvancedBilling.Requests.SubscriptionComponents;
using RSubProducts = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using RStatus = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using RSubs = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Plan = Maxio product, brand = Maxio product family,
/// shopper = Maxio customer whose reference is the ApplicationUser id.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly MaxioClaims _claims;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, MaxioClaims claims, ILogger<BillingService> log)
    {
        _client = client;
        _users = users;
        _brands = brands;
        _claims = claims;
        _log = log;
    }

    // ---------------------------------------------------------------- identity

    private async Task<ApplicationUser> CallerAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "The caller is not a known user.");
    }

    /// <summary>The Maxio customer reference for a shopper: the stable username carried in the JWT.</summary>
    private static string Ref(ApplicationUser user) => user.UserName ?? user.Id;

    private static bool SameState(SubscriptionState? s, SubscriptionState expected) => s != null && s == expected;

    private static bool IsLive(SubscriptionState? s) => SameState(s, SubscriptionState.Active) || SameState(s, SubscriptionState.Trialing);

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var resp = await MaxioGateway.Read(() => _client.Subscriptions.ReadSubscription(
            new RSubs.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return resp.Subscription;
    }

    /// <summary>Reads the subscription and requires that it belongs to the caller; otherwise 404 (no existence leak).</summary>
    private async Task<Subscription> OwnedAsync(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var user = await CallerAsync(principal);
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.Customer?.Reference == null || !string.Equals(sub.Customer.Reference, Ref(user), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.ToString(),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        NextBillingDate = s.CurrentPeriodEndsAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };

    // ---------------------------------------------------------------- plans

    private async Task<List<string>> BrandNamesAsync()
        => (await _brands.ListAsync()).Select(b => b.Brand).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();

    /// <summary>Plans the shop offers: non-archived Maxio products in a family named like a catalog brand that need no card.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> OfferedAsync(CancellationToken ct)
    {
        var brands = await BrandNamesAsync();
        var plans = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var batch = await MaxioGateway.Read(() => _client.Products.ListProducts(
                new RProducts.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            plans.AddRange(batch.Select(b => b.Product));
            if (batch.Count < PageSize) break;
        }
        var offered = plans.Where(p => p.ArchivedAt == null
                                       && p.RequireCreditCard != true
                                       && p.ProductFamily?.Name != null
                                       && brands.Any(b => string.Equals(b, p.ProductFamily.Name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return (offered, truncated);
    }

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedAsync(ct);
        return new ListPlansResponse
        {
            Truncated = truncated,
            Plans = plans.Select(p => new PlanDto
            {
                PlanId = p.Id ?? 0,
                Handle = p.Handle ?? "",
                Name = p.Name ?? "",
                MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
                Brand = p.ProductFamily?.Name ?? "",
            }).ToList()
        };
    }

    private async Task<Product> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan list could not be read completely; try again later.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscribe

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(Ref(user), ct);
        if (existing != null) return existing.Value;

        using var claim = _claims.Acquire($"customer:{Ref(user)}");
        existing = await FindCustomerAsync(Ref(user), ct);
        if (existing != null) return existing.Value;

        var email = user.Email ?? user.UserName ?? user.Id;
        var local = email.Split('@')[0];
        try
        {
            var created = await MaxioGateway.Write(() => _client.Customers.CreateCustomer(
                new RCustomers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = Ref(user),
                        }
                    }
                }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.CreateCustomerError e) => e.TryGetCustomerErrorResponse1(out var p) ? MaxioGateway.Json(p) : null);
            return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
        }
        catch (UnknownOutcomeException ex)
        {
            // Settle: the customer may have been created before the connection failed.
            var settled = await FindCustomerAsync(Ref(user), ct);
            if (settled != null) return settled.Value;
            throw new BillingException(503, "The billing system is unavailable; try again later.", ex);
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await MaxioGateway.Read(() => _client.Customers.ReadCustomerByReference(
                new RCustomers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return resp.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string? planHandle, CancellationToken ct)
    {
        var user = await CallerAsync(principal);
        var plan = await RequireOfferedAsync(planHandle, ct);
        var customerId = await EnsureCustomerAsync(user, ct);

        using var claim = _claims.Acquire($"subscribe:{Ref(user)}:{plan.Handle}");

        var current = await MaxioGateway.Read(() => _client.Customers.ListCustomerSubscriptions(
            new RCustomers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        if (current.Any(s => s.Subscription.Product?.Handle == plan.Handle
                             && !SameState(s.Subscription.State, SubscriptionState.Canceled)
                             && !SameState(s.Subscription.State, SubscriptionState.Expired)))
            throw new BillingException(409, "You already have a subscription to this plan.");

        var reference = $"eshop-{Guid.NewGuid():N}";
        try
        {
            var resp = await MaxioGateway.Write(() => _client.Subscriptions.CreateSubscription(
                new RSubs.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            // No card details: bill by invoice instead of charging a stored card.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            _log.LogInformation("Maxio subscription {Id} created for plan {Plan}", resp.Subscription.Id, plan.Handle);
            return ToDto(resp.Subscription);
        }
        catch (UnknownOutcomeException ex)
        {
            // Settle: find the subscription by the reference we sent.
            var subs = await MaxioGateway.Read(() => _client.Customers.ListCustomerSubscriptions(
                new RCustomers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
            var match = subs.FirstOrDefault(s => s.Subscription.Reference == reference);
            if (match != null) return ToDto(match.Subscription);
            throw new BillingException(503, "The billing system is unavailable; the subscription was not created.", ex);
        }
    }

    // ---------------------------------------------------------------- read

    public async Task<SubscriptionDto> GetAsync(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(principal, id, ct);
        var dto = ToDto(sub);
        dto.Paid = await IsPaidAsync(sub, ct);
        return dto;
    }

    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        if (sub.BalanceInCents > 0) return false;

        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "Could not determine whether the subscription is paid.");
            var resp = await MaxioGateway.Read(() => _client.Invoices.ListInvoices(
                new RInvoices.ListInvoicesRequest { SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize },
                cancellationToken: ct));
            foreach (var inv in resp.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (resp.Invoices.Count < PageSize) return true;
        }
    }

    // ---------------------------------------------------------------- lifecycle

    private async Task<SubscriptionDto> SettleAsync(int id, Func<Subscription, bool> reached, Exception cause, CancellationToken ct)
    {
        try
        {
            var sub = await ReadSubscriptionAsync(id, ct);
            if (reached(sub)) return ToDto(sub);
        }
        catch (BillingException) { /* fall through to unknown */ }
        throw new BillingException(503, "The billing system did not confirm the change; check the subscription before retrying.", cause);
    }

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(principal, id, ct);
        if (!IsLive(sub.State)) throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be paused.");
        using var claim = _claims.Acquire($"sub:{id}");
        try
        {
            var r = await MaxioGateway.Write(() => _client.SubscriptionStatus.PauseSubscription(
                new RStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            return ToDto(r.Subscription);
        }
        catch (UnknownOutcomeException ex) { return await SettleAsync(id, s => SameState(s.State, SubscriptionState.OnHold), ex, ct); }
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(principal, id, ct);
        if (!SameState(sub.State, SubscriptionState.OnHold)) throw new BillingException(409, $"A subscription in state '{sub.State}' is not paused.");
        using var claim = _claims.Acquire($"sub:{id}");
        return await ResumeCoreAsync(id, ct);
    }

    private async Task<SubscriptionDto> ResumeCoreAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await MaxioGateway.Write(() => _client.SubscriptionStatus.ResumeSubscription(
                new RStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            return ToDto(r.Subscription);
        }
        catch (UnknownOutcomeException ex) { return await SettleAsync(id, s => !SameState(s.State, SubscriptionState.OnHold), ex, ct); }
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(principal, id, ct);
        if (SameState(sub.State, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is already cancelled.");
        using var claim = _claims.Acquire($"sub:{id}");
        try
        {
            var r = await MaxioGateway.Write(() => _client.SubscriptionStatus.CancelSubscription(
                new RStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.CancelSubscriptionError e) =>
                    e.TryGetCancelSubscriptionErrorResponse(out var p) ? MaxioGateway.Json(p) : null);
            return ToDto(r.Subscription);
        }
        catch (UnknownOutcomeException ex) { return await SettleAsync(id, s => SameState(s.State, SubscriptionState.Canceled), ex, ct); }
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var sub = await OwnedAsync(principal, id, ct);
        if (!SameState(sub.State, SubscriptionState.Canceled)) throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        using var claim = _claims.Acquire($"sub:{id}");
        return await ReactivateAsync(id, ct);
    }

    private async Task<SubscriptionDto> ReactivateAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await MaxioGateway.Write(() => _client.SubscriptionStatus.ReactivateSubscription(
                new RStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            return ToDto(r.Subscription);
        }
        catch (UnknownOutcomeException ex) { return await SettleAsync(id, s => !SameState(s.State, SubscriptionState.Canceled), ex, ct); }
    }

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal principal, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedAsync(planHandle, ct);
        var sub = await OwnedAsync(principal, id, ct);
        if (sub.Product?.Handle == plan.Handle && !SameState(sub.State, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already on this plan.");

        using var claim = _claims.Acquire($"sub:{id}");

        if (SameState(sub.State, SubscriptionState.Canceled))
        {
            // Change the plan on the cancelled subscription, then reactivate it so the shopper ends up on the new plan.
            try
            {
                await MaxioGateway.Write(() => _client.Subscriptions.UpdateSubscription(
                    new RSubs.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, cancellationToken: ct),
                    (MaxioAdvancedBilling.Errors.UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            }
            catch (UnknownOutcomeException) { /* the re-read below settles it */ }
            await ReactivateAsync(id, ct);
        }
        else
        {
            if (SameState(sub.State, SubscriptionState.OnHold)) await ResumeCoreAsync(id, ct);
            try
            {
                await MaxioGateway.Write(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new RSubProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: ct),
                    (MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            }
            catch (UnknownOutcomeException) { /* the re-read below settles it */ }
        }

        var after = await ReadSubscriptionAsync(id, ct);
        if (after.Product?.Handle != plan.Handle || SameState(after.State, SubscriptionState.Canceled))
            throw new BillingException(503, "The billing system did not confirm the plan switch; check the subscription before retrying.");
        return ToDto(after);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> UsageAsync(ClaimsPrincipal principal, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar day formatted YYYY-MM-DD.");
        await OwnedAsync(principal, id, ct);

        var comps = await MaxioGateway.Read(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new RSubComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component)
            .Where(c => c.ComponentId != null && c.Kind != null && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // Widen the window by a day each side (the site's time zone decides the day); keep entries whose own date matches.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var c in metered)
        {
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { result.Truncated = true; break; }
                var usages = await MaxioGateway.Read(() => _client.SubscriptionComponents.ListUsages(
                    new RSubComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    total += QuantityOf(u.Quantity);
                }
                if (usages.Count < PageSize) break;
            }
            result.Components.Add(new UsageComponentDto
            {
                ComponentId = c.ComponentId!.Value,
                Handle = c.ComponentHandle,
                Name = c.Name,
                Unit = c.UnitName,
                Quantity = total,
            });
        }
        return result;
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return string.Join("-", sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");
        if (req.MonthlyPrice == null || req.MonthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = req.MonthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents) || cents > long.MaxValue) throw new BillingException(400, "monthlyPrice must have at most two decimal places.");

        var brand = (await BrandNamesAsync()).FirstOrDefault(b => string.Equals(b, req.Brand!.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new BillingException(422, $"'{req.Brand}' is not a brand in the catalog.");
        var handle = Slug(req.Name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        using var claim = _claims.Acquire($"plan:{handle}");
        var family = await FindOrCreateFamilyAsync(brand, ct);

        try
        {
            var created = await MaxioGateway.Write(() => _client.Products.CreateProduct(
                new RProducts.CreateProductRequest
                {
                    ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name!.Trim(),
                            Handle = handle,
                            Description = req.Name!.Trim(),
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.CreateProductError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            return ToPlan(created.Product, brand);
        }
        catch (UnknownOutcomeException ex)
        {
            try
            {
                var found = await MaxioGateway.Read(() => _client.Products.ReadProductByHandle(
                    new RProducts.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
                return ToPlan(found.Product, brand);
            }
            catch (BillingException) { throw new BillingException(503, "The billing system is unavailable; the plan was not confirmed.", ex); }
        }
    }

    private static PlanDto ToPlan(Product p, string brand) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Brand = brand,
    };

    private async Task<int> FindOrCreateFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await MaxioGateway.Read(() => _client.ProductFamilies.ListProductFamilies(
                new RProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        using var claim = _claims.Acquire($"family:{brand.ToLowerInvariant()}");
        existing = await Find();
        if (existing != null) return existing.Value;
        try
        {
            var created = await MaxioGateway.Write(() => _client.ProductFamilies.CreateProductFamily(
                new RProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
                }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
            return created.ProductFamily.Id ?? throw new BillingException(502, "The billing system returned no product family id.");
        }
        catch (UnknownOutcomeException ex)
        {
            existing = await Find();
            if (existing != null) return existing.Value;
            throw new BillingException(503, "The billing system is unavailable; try again later.", ex);
        }
    }

    public async Task<CurrencyPriceResponse> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price == null || req.Price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (req.Price != decimal.Truncate(req.Price.Value) || req.Price > int.MaxValue)
            throw new BillingException(400, "price must be a whole number of currency units.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        Product plan;
        try
        {
            plan = (await MaxioGateway.Read(() => _client.Products.ReadProduct(
                new RProducts.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Plan not found."); }

        var brands = await BrandNamesAsync();
        if (plan.ArchivedAt != null || plan.ProductFamily?.Name == null
            || !brands.Any(b => string.Equals(b, plan.ProductFamily.Name, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(404, "Plan not found.");
        if (plan.DefaultProductPricePointId == null) throw new BillingException(409, "The plan has no price point to price in another currency.");

        // Whether the currency is enabled on the site is Maxio's call: its 422 reason is passed back to the caller.
        using var claim = _claims.Acquire($"ccy:{planId}:{currency}");
        var ppId = plan.DefaultProductPricePointId.Value;
        try
        {
            var resp = await MaxioGateway.Write(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new RPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = (int)req.Price.Value, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError e) =>
                    e.TryGetErrorArrayMapResponse1(out var p) ? MaxioGateway.Json(p) : null);
            var echoed = resp.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceResponse { PlanId = planId, Currency = currency, Price = (decimal)(echoed?.Price ?? (double)req.Price.Value) };
        }
        catch (UnknownOutcomeException ex)
        {
            throw new BillingException(503, "The billing system did not confirm the currency price; re-read the plan before retrying.", ex);
        }
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a calendar day formatted YYYY-MM-DD.");

        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }

        if (!(IsLive(sub.State) || SameState(sub.State, SubscriptionState.PastDue)))
            throw new BillingException(409, $"A subscription in state '{sub.State}' has no next billing date to set.");

        // Maxio dates are site-local; the offset on its own timestamps tells us the site's current offset.
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (at <= DateTimeOffset.UtcNow) throw new BillingException(422, "The next billing date must be in the future.");

        using var claim = _claims.Acquire($"sub:{id}");
        try
        {
            await MaxioGateway.Write(() => _client.Subscriptions.UpdateSubscription(
                new RSubs.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: ct),
                (MaxioAdvancedBilling.Errors.UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var p) ? MaxioGateway.Errors(p) : null);
        }
        catch (UnknownOutcomeException) { /* settled by the re-read below */ }

        var after = await ReadSubscriptionAsync(id, ct);
        var dto = ToDto(after);
        if (after.CurrentPeriodEndsAt == null || DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) != day)
            throw new BillingException(503, "The billing system did not confirm the new billing date; check the subscription before retrying.");
        return dto;
    }
}
