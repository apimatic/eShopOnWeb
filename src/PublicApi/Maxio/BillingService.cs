using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record BrandDto(int Id, string Name);

public record PlanDto(
    int PlanId, string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit, BrandDto? Brand);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionDto(
    int SubscriptionId, string? State, bool Paid, long? BalanceInCents, PlanRefDto? Plan,
    DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, string? Note = null);

public record PlanRefDto(int? PlanId, string? Handle, string? Name);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, int Entries);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool IsComplete);

/// <summary>The application's billing operations. Maxio is the system of record; nothing is stored locally but claims.</summary>
public class BillingService
{
    /// <summary>Total budget for one handler: every Maxio call of a request shares one token.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const string BrandHandlePrefix = "brand-";

    private readonly MaxioGateway _maxio;
    private readonly MaxioClaimStore _claims;
    private readonly CatalogContext _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway maxio, MaxioClaimStore claims, CatalogContext catalog,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    /// <summary>Runs a handler's whole Maxio sequence under one budget linked to the request's own token.</summary>
    public async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioFailure(504, "The billing system did not answer in time.", outcomeUnknown: true);
        }
    }

    // ---------------------------------------------------------------- 1. plans

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Bounded(async t =>
    {
        var (products, complete) = await ListOffered(t);
        var brands = await _catalog.CatalogBrands.AsNoTracking().ToListAsync(t);
        return new PlanListDto(products.Select(p => ToPlan(p, brands)).ToList(), complete);
    }, ct);

    /// <summary>The set of plans the app offers: every non-archived product, walked page by page up to a cap.</summary>
    private async Task<(List<Product> Products, bool Complete)> ListOffered(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await _maxio.Read((c, o) => c.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PageSize }, o, ct));
            all.AddRange(items.Select(i => i.Product).Where(x => x is not null)!);
            if (items.Count < PageSize) return (all.Where(x => x.ArchivedAt is null).ToList(), true);
        }
        return (all.Where(x => x.ArchivedAt is null).ToList(), false);
    }

    private async Task<Product> RequireOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw MaxioFailure.BadRequest("A plan handle is required.");
        var (products, complete) = await ListOffered(ct);
        var hit = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (hit is not null) return hit;
        if (!complete) throw new MaxioFailure(503, "The list of plans could not be read completely; try again.");
        throw MaxioFailure.NotFound($"There is no plan with handle '{handle}'.");
    }

    private static PlanDto ToPlan(Product p, IReadOnlyList<Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand> brands)
    {
        BrandDto? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh is not null && fh.StartsWith(BrandHandlePrefix, StringComparison.Ordinal) &&
            int.TryParse(fh.AsSpan(BrandHandlePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var b = brands.FirstOrDefault(x => x.Id == id);
            if (b is not null) brand = new BrandDto(b.Id, b.Brand);
        }
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.Description, cents,
            cents / 100m, p.Interval, p.IntervalUnit?.Value, brand);
    }

    // ---------------------------------------------------------------- 2. subscribe

    public Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequireOffered(planHandle, t);
        var customerId = await EnsureCustomer(caller, t);

        // Already holding this plan (not cancelled/expired)? Several plans at once are fine; the same plan twice is not.
        var existing = await _maxio.Read((c, o) => c.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, o, t));
        if (existing.Any(s => s.Subscription?.Product?.Id == plan.Id &&
                              s.Subscription.State != SubscriptionState.Canceled &&
                              s.Subscription.State != SubscriptionState.Expired))
        {
            throw MaxioFailure.Conflict($"You already have a subscription to plan '{plan.Handle}'.");
        }

        var key = $"sub:{caller}:{plan.Handle}";
        await TakeClaim(key, "A subscription to this plan is already being created.", t);

        var site = await _maxio.Read((c, o) => c.Sites.ReadSite(o, t));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = Guid.NewGuid().ToString("N");
        try
        {
            var created = await _maxio.Write((c, o) => c.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductId = plan.Id,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, o, t));
            await _claims.Release(key, t);
            return await ToDto(created.Subscription, t);
        }
        catch (MaxioFailure ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed: look it up by the reference we sent before answering.
            var found = await FindByReference(reference, t);
            if (found is not null)
            {
                await _claims.Release(key, t);
                return await ToDto(found, t);
            }
            await _claims.MarkUnknown(key, t);
            throw;
        }
        catch (MaxioFailure)
        {
            await _claims.Release(key, t); // a definite refusal: nothing was created
            throw;
        }
    }, ct);

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Read((c, o) => c.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, o, ct));
            return r.Subscription;
        }
        catch (MaxioFailure ex) when (ex.StatusCode == 404)
        {
            return null;
        }
        catch (MaxioFailure)
        {
            return null; // the outcome stays unknown; the caller records it
        }
    }

    /// <summary>The Maxio customer whose reference is the caller's name; created on first use.</summary>
    private async Task<int> EnsureCustomer(string caller, CancellationToken ct)
    {
        var found = await TryReadCustomer(caller, ct);
        if (found is not null) return found.Value;

        var key = $"cust:{caller}";
        if (!await _claims.TryClaim(key, ct))
        {
            // Someone else is creating it (or did): wait for it to show up instead of creating a second one.
            for (var i = 0; i < 5; i++)
            {
                found = await TryReadCustomer(caller, ct);
                if (found is not null) return found.Value;
                await Task.Delay(500, ct);
            }
            throw MaxioFailure.Conflict("Your billing account is being created; try again.");
        }

        var user = await _users.FindByNameAsync(caller);
        var email = user?.Email ?? (caller.Contains('@') ? caller : $"{caller}@users.invalid");
        var local = email.Split('@')[0];
        try
        {
            var created = await _maxio.Write((c, o) => c.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = caller,
                        },
                    },
                }, o, ct));
            var id = created.Customer.Id ?? throw new MaxioFailure(502, "Maxio created the customer without an id.", true);
            await _claims.Complete(key, id.ToString(CultureInfo.InvariantCulture), ct);
            return id;
        }
        catch (MaxioFailure ex) when (ex.OutcomeUnknown)
        {
            found = await TryReadCustomer(caller, ct);
            if (found is not null) { await _claims.Complete(key, found.Value.ToString(CultureInfo.InvariantCulture), ct); return found.Value; }
            await _claims.MarkUnknown(key, ct);
            throw;
        }
        catch (MaxioFailure)
        {
            await _claims.Release(key, ct);
            throw;
        }
    }

    private async Task<int?> TryReadCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Read((c, o) => c.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, o, ct));
            return string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal) ? r.Customer.Id : null;
        }
        catch (MaxioFailure ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 3. read

    public Task<SubscriptionDto> GetSubscription(string caller, int id, CancellationToken ct) => Bounded(async t =>
        await ToDto(await ReadOwned(caller, id, t), t), ct);

    /// <summary>Reads a subscription and refuses (404) unless it belongs to the caller.</summary>
    private async Task<Subscription> ReadOwned(string caller, int id, CancellationToken ct)
    {
        var s = (await _maxio.Read((c, o) => c.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, o, ct))).Subscription;
        if (!string.Equals(s.Customer?.Reference, caller, StringComparison.OrdinalIgnoreCase))
        {
            throw MaxioFailure.NotFound($"There is no subscription {id}.");
        }
        return s;
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var paid = await IsPaid(s, ct);
        return new SubscriptionDto(
            s.Id ?? 0, s.State?.Value, paid, s.BalanceInCents,
            s.Product is null ? null : new PlanRefDto(s.Product.Id, s.Product.Handle, s.Product.Name),
            s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    /// <summary>True when the shopper owes nothing: no balance on the subscription and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return false;
        if (s.Id is null) throw new MaxioFailure(502, "Maxio returned a subscription without an id.");
        var subId = s.Id.Value;
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var invoices = await _maxio.Read((c, o) => c.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = subId, Status = InvoiceStatus.Open, Page = p, PerPage = PageSize }, o, ct));
            foreach (var i in invoices.Invoices)
            {
                if (decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0m)
                    return false;
            }
            if (invoices.Invoices.Count < PageSize) return true;
        }
        throw new MaxioFailure(503, "The invoices of this subscription could not be read completely; try again.");
    }

    // ---------------------------------------------------------------- 4/5. pause, resume, cancel, restart

    public Task<SubscriptionDto> Pause(string caller, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await ReadOwned(caller, id, t);
        if (s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused)
            throw MaxioFailure.Conflict("The subscription is already paused.");
        return await Transition(caller, id, t,
            (c, o) => c.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, o, t),
            after => after.State == SubscriptionState.OnHold || after.State == SubscriptionState.Paused);
    }, ct);

    public Task<SubscriptionDto> Resume(string caller, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await ReadOwned(caller, id, t);
        if (s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Paused)
            throw MaxioFailure.Conflict($"Only a paused subscription can be resumed; this one is {s.State?.Value}.");
        return await Transition(caller, id, t,
            (c, o) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, o, t),
            after => after.State != SubscriptionState.OnHold && after.State != SubscriptionState.Paused);
    }, ct);

    public Task<SubscriptionDto> Cancel(string caller, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await ReadOwned(caller, id, t);
        if (s.State == SubscriptionState.Canceled) throw MaxioFailure.Conflict("The subscription is already cancelled.");
        return await Transition(caller, id, t,
            (c, o) => c.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, o, t),
            after => after.State == SubscriptionState.Canceled);
    }, ct);

    public Task<SubscriptionDto> Restart(string caller, int id, CancellationToken ct) => Bounded(async t =>
    {
        var s = await ReadOwned(caller, id, t);
        if (s.State != SubscriptionState.Canceled)
            throw MaxioFailure.Conflict($"Only a cancelled subscription can be restarted; this one is {s.State?.Value}.");
        var key = $"act:{id}:restart";
        await TakeClaim(key, "This subscription is already being restarted.", t);
        try
        {
            return await Transition(caller, id, t, (c, o) => Reactivate(c, o, id, t), after => after.State != SubscriptionState.Canceled);
        }
        finally
        {
            await ReleaseQuietly(key);
        }
    }, ct);

    private static Task<SubscriptionResponse> Reactivate(MaxioAdvancedBilling.MaxioAdvancedBillingClient c,
        MaxioAdvancedBilling.Core.RequestOptions? o, int id, CancellationToken ct) =>
        c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
        }, o, ct);

    /// <summary>Runs one state-changing write; when its outcome is unknown, re-reads the subscription and settles from it.</summary>
    private async Task<SubscriptionDto> Transition(string caller, int id, CancellationToken ct,
        Func<MaxioAdvancedBilling.MaxioAdvancedBillingClient, MaxioAdvancedBilling.Core.RequestOptions?, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> landed)
    {
        try
        {
            var r = await _maxio.Write(write);
            return await ToDto(r.Subscription, ct);
        }
        catch (MaxioFailure ex) when (ex.OutcomeUnknown)
        {
            Subscription now;
            try { now = await ReadOwned(caller, id, ct); }
            catch (MaxioFailure) { throw; } // still unknown: the original failure says so
            if (landed(now)) return await ToDto(now, ct);
            throw new MaxioFailure(502, "The change did not take effect; it is safe to try again.", false, ex);
        }
    }

    // ---------------------------------------------------------------- 6. switch

    public Task<SubscriptionDto> Switch(string caller, int id, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var target = await RequireOffered(planHandle, t);
        var s = await ReadOwned(caller, id, t);
        if (s.Product?.Id == target.Id && s.State != SubscriptionState.Canceled)
            throw MaxioFailure.Conflict($"The subscription is already on plan '{target.Handle}'.");

        var key = $"act:{id}:switch:{target.Handle}";
        await TakeClaim(key, "A switch of this subscription is already in progress.", t);
        try
        {
            // Maxio only migrates a live subscription: bring a cancelled or paused one back first.
            if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid)
            {
                await Transition(caller, id, t, (c, o) => Reactivate(c, o, id, t), after => after.State != SubscriptionState.Canceled);
            }
            else if (s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused)
            {
                await Transition(caller, id, t,
                    (c, o) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, o, t),
                    after => after.State != SubscriptionState.OnHold && after.State != SubscriptionState.Paused);
            }
            else if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            {
                throw MaxioFailure.Conflict($"A subscription that is {s.State?.Value} cannot be switched to another plan.");
            }

            try
            {
                var r = await _maxio.Write((c, o) => c.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductId = target.Id },
                        },
                    }, o, t));
                return await ToDto(r.Subscription, t);
            }
            catch (MaxioFailure ex) when (ex.OutcomeUnknown)
            {
                var now = await ReadOwned(caller, id, t);
                if (now.Product?.Id == target.Id) return await ToDto(now, t);
                throw new MaxioFailure(502, "The switch did not take effect; it is safe to try again.", false, ex);
            }
        }
        finally
        {
            await ReleaseQuietly(key);
        }
    }, ct);

    // ---------------------------------------------------------------- 7. usage

    public Task<UsageDto> GetUsage(string caller, int id, DateOnly day, CancellationToken ct) => Bounded(async t =>
    {
        await ReadOwned(caller, id, t);
        var components = await _maxio.Read((c, o) => c.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, o, t));

        // The day is the one Maxio reports on the usage itself (the site's own calendar). Maxio's since/until filter
        // works on UTC dates (observed in the sandbox), so ask for a window wide enough to hold every zone's version of
        // that day and keep only the entries whose own date is the one asked for.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        var complete = true;
        foreach (var comp in components.Select(x => x.Component).Where(x => x is { ComponentId: not null } && x.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = comp!.ComponentId!.Value;
            decimal total = 0;
            var entries = 0;
            var finished = false;
            for (var page = 1; page <= MaxPages && !finished; page++)
            {
                var p = page;
                var usages = await _maxio.Read((c, o) => c.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = MaxioAdvancedBilling.Models.AnyOf.SubscriptionIdOrReference.Int(id),
                        ComponentId = MaxioAdvancedBilling.Models.AnyOf.ComponentIdModel.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PageSize,
                    }, o, t));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // Only usage recorded on the requested day, by the date Maxio reports for it.
                    if (u.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                    entries++;
                    total += QuantityOf(u);
                }
                if (usages.Count < PageSize) finished = true;
            }
            if (!finished) complete = false;
            result.Add(new UsageComponentDto(componentId, comp.Name, comp.UnitName, total, entries));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, complete);
    }, ct);

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0m;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        if (u.Quantity.TryGetInt(out var i)) return i;
        return 0m;
    }

    // ---------------------------------------------------------------- 8. new plan

    public Task<PlanDto> CreatePlan(string? name, decimal price, int? brandId, string? brandName, string? description, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw MaxioFailure.BadRequest("A plan name is required.");
        var cents = ToCents(price);
        var brand = await ResolveBrand(brandId, brandName, t);
        var slug = Slug(name);
        if (slug.Length == 0) throw MaxioFailure.BadRequest("The plan name must contain letters or digits.");

        var familyId = await EnsureFamily(brand, t);

        var key = $"plan:{brand.Id}:{slug}";
        await TakeClaim(key, $"A plan named '{name.Trim()}' already exists for brand '{brand.Brand}'.", t);
        var handle = $"{slug}-b{brand.Id}";
        if (handle.Length > 100) handle = handle[..100];
        try
        {
            var created = await _maxio.Write((c, o) => c.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = string.IsNullOrWhiteSpace(description) ? name.Trim() : description.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    },
                },
            }, o, t));
            await _claims.Complete(key, created.Product.Id?.ToString(CultureInfo.InvariantCulture), t);
            return ToPlan(created.Product, new[] { brand });
        }
        catch (MaxioFailure ex) when (ex.OutcomeUnknown)
        {
            try
            {
                var found = await _maxio.Read((c, o) => c.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, o, t));
                await _claims.Complete(key, found.Product.Id?.ToString(CultureInfo.InvariantCulture), t);
                return ToPlan(found.Product, new[] { brand });
            }
            catch (MaxioFailure inner) when (inner.StatusCode == 404)
            {
                await _claims.Release(key, t);
                throw new MaxioFailure(502, "The plan was not created; it is safe to try again.", false, ex);
            }
            catch (MaxioFailure)
            {
                await _claims.MarkUnknown(key, t);
                throw;
            }
        }
        catch (MaxioFailure)
        {
            await _claims.Release(key, t);
            throw;
        }
    }, ct);

    private async Task<Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand> ResolveBrand(int? brandId, string? brandName, CancellationToken ct)
    {
        var brands = await _catalog.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var hit = brandId is > 0
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : !string.IsNullOrWhiteSpace(brandName)
                ? brands.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase))
                : null;
        if (hit is null)
        {
            throw MaxioFailure.BadRequest(brandId is null && string.IsNullOrWhiteSpace(brandName)
                ? "A brand is required (brandId or brand)."
                : "The brand is not one of the brands in the catalog.");
        }
        return hit;
    }

    /// <summary>One Maxio product family per catalog brand, found or created by handle.</summary>
    private async Task<int> EnsureFamily(Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand brand, CancellationToken ct)
    {
        var handle = BrandHandlePrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        var found = await FindFamily(handle, ct);
        if (found is not null) return found.Value;

        var key = $"family:{brand.Id}";
        if (!await _claims.TryClaim(key, ct))
        {
            for (var i = 0; i < 5; i++)
            {
                found = await FindFamily(handle, ct);
                if (found is not null) return found.Value;
                await Task.Delay(500, ct);
            }
            throw MaxioFailure.Conflict("The brand's product family is being created; try again.");
        }
        try
        {
            var created = await _maxio.Write((c, o) => c.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                    },
                }, o, ct));
            var id = created.ProductFamily.Id ?? throw new MaxioFailure(502, "Maxio created the product family without an id.", true);
            await _claims.Complete(key, id.ToString(CultureInfo.InvariantCulture), ct);
            return id;
        }
        catch (MaxioFailure ex) when (ex.OutcomeUnknown)
        {
            found = await FindFamily(handle, ct);
            if (found is not null) { await _claims.Complete(key, found.Value.ToString(CultureInfo.InvariantCulture), ct); return found.Value; }
            await _claims.MarkUnknown(key, ct);
            throw;
        }
        catch (MaxioFailure)
        {
            await _claims.Release(key, ct);
            throw;
        }
    }

    private async Task<int?> FindFamily(string handle, CancellationToken ct)
    {
        var list = await _maxio.Read((c, o) => c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), o, ct));
        return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
    }

    // ---------------------------------------------------------------- 9. currency price

    public Task<object> AddCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct) => Bounded<object>(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw MaxioFailure.BadRequest("The currency must be a three-letter code such as EUR.");
        var code = currency.Trim().ToUpperInvariant();
        if (price <= 0m || decimal.Truncate(price) != price)
            throw MaxioFailure.BadRequest("A currency price must be a whole amount greater than zero: Maxio takes it as a whole number.");

        // The plan must be one the app offers.
        var (products, complete) = await ListOffered(t);
        var plan = products.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
        {
            if (!complete) throw new MaxioFailure(503, "The list of plans could not be read completely; try again.");
            throw MaxioFailure.NotFound($"There is no plan {planId}.");
        }
        var pricePointId = plan.DefaultProductPricePointId
            ?? throw MaxioFailure.Conflict("The plan has no default price point to price in another currency.");

        // The currency must be one the site defines.
        var site = (await _maxio.Read((c, o) => c.Sites.ReadSite(o, t))).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw MaxioFailure.BadRequest($"{code} is the site's own currency; the plan's price is already in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw MaxioFailure.BadRequest($"{code} is not a currency defined on the billing site.");

        var key = $"ccy:{planId}:{code}";
        await TakeClaim(key, $"The plan already has a {code} price.", t);
        try
        {
            var r = await _maxio.Write((c, o) => c.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice
                            {
                                Currency = code,
                                Price = CurrencyUnits(price),
                                Role = CurrencyPriceRole.Baseline,
                            },
                        },
                    },
                }, o, t));
            await _claims.Complete(key, pricePointId.ToString(CultureInfo.InvariantCulture), t);
            return (object)new
            {
                planId,
                currency = code,
                prices = r.CurrencyPrices.Select(p => new { p.Currency, p.Price, p.FormattedPrice, role = p.Role?.Value }).ToList(),
            };
        }
        catch (MaxioFailure ex) when (ex.OutcomeUnknown)
        {
            var pp = await _maxio.Read((c, o) => c.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = MaxioAdvancedBilling.Models.AnyOf.ProductIdModel.Int(planId),
                PricePointId = MaxioAdvancedBilling.Models.AnyOf.PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, o, t));
            var hit = pp.PricePoint.CurrencyPrices?.Where(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hit is { Count: > 0 })
            {
                await _claims.Complete(key, pricePointId.ToString(CultureInfo.InvariantCulture), t);
                return (object)new { planId, currency = code, prices = hit.Select(p => new { p.Currency, p.Price, p.FormattedPrice, role = p.Role?.Value }).ToList() };
            }
            await _claims.Release(key, t);
            throw new MaxioFailure(502, "The price was not saved; it is safe to try again.", false, ex);
        }
        catch (MaxioFailure)
        {
            await _claims.Release(key, t);
            throw;
        }
    }, ct);

    /// <summary>
    /// <c>CreateProductCurrencyPrice.Price</c> is an int and is named "price" (the product's own field is
    /// "price_in_cents"), so it is taken as whole currency units. The sandbox site defines no second currency,
    /// so this could not be confirmed live; a fractional amount is refused rather than rounded.
    /// </summary>
    private static int CurrencyUnits(decimal price) => checked((int)price);

    // ---------------------------------------------------------------- 10. next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct) => Bounded(async t =>
    {
        var s = (await _maxio.Read((c, o) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, o, t))).Subscription;
        if (s.State is null || !(s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing ||
                                 s.State == SubscriptionState.PastDue || s.State == SubscriptionState.SoftFailure ||
                                 s.State == SubscriptionState.Unpaid))
        {
            throw MaxioFailure.Conflict($"A subscription that is {s.State?.Value} is not billed, so it has no next billing date to set.");
        }
        // Noon in the site's own time zone (the offset Maxio reports for the subscription), so the local date is the one asked for.
        var offset = s.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        if (at <= DateTimeOffset.UtcNow) throw MaxioFailure.BadRequest("The next billing date must be in the future.");

        try
        {
            await _maxio.Write((c, o) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, o, t));
        }
        catch (MaxioFailure ex) when (ex.OutcomeUnknown)
        {
            var now = (await _maxio.Read((c, o) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, o, t))).Subscription;
            if (!SameDay(now, date)) throw new MaxioFailure(502, "The date was not saved; it is safe to try again.", false, ex);
        }

        // Maxio's answer to the update carries no next-billing field: read the subscription back and check it.
        var after = (await _maxio.Read((c, o) => c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, o, t))).Subscription;
        if (!SameDay(after, date))
        {
            throw new MaxioFailure(502, "Maxio accepted the update but the subscription's next billing date did not change.");
        }
        return await ToDto(after, t);
    }, ct);

    private static bool SameDay(Subscription s, DateOnly date) =>
        s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date;

    // ---------------------------------------------------------------- helpers

    private async Task TakeClaim(string key, string conflictReason, CancellationToken ct)
    {
        if (!await _claims.TryClaim(key, ct)) throw MaxioFailure.Conflict(conflictReason);
    }

    private async Task ReleaseQuietly(string key)
    {
        try { await _claims.Release(key, CancellationToken.None); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not release claim {Key}", key); }
    }

    private static long ToCents(decimal price)
    {
        if (price <= 0m) throw MaxioFailure.BadRequest("The price must be greater than zero.");
        if (decimal.Round(price, 2) != price) throw MaxioFailure.BadRequest("The price can have at most two decimals.");
        return (long)decimal.Round(price * 100m);
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
