using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing, with Maxio as the system of record. Nothing about a subscription is stored
/// here; the only local state is the short-lived claim that stops a duplicate write.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 50;
    private const int MaxInvoicePages = 20;
    private const int MaxUsagePages = 20;
    private const int MaxFamilyProductPages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(3);
    private static readonly Regex BrandHandle = new("^eshop-brand-(\\d+)$", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly IAppLogger<BillingService> _log;
    private readonly TimeProvider _time;

    private CancellationToken _callerCt;
    private CancellationToken _ct;

    public BillingService(MaxioAdvancedBillingClient client, IRepository<CatalogBrand> brands, CatalogContext db,
        IAppLogger<BillingService> log)
        : this(client, brands, db, log, TimeProvider.System)
    {
    }

    public BillingService(MaxioAdvancedBillingClient client, IRepository<CatalogBrand> brands, CatalogContext db,
        IAppLogger<BillingService> log, TimeProvider time)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _log = log;
        _time = time;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>All SDK calls of one request share one budget; a remedy spends what is left.</summary>
    private CancellationTokenSource Begin(CancellationToken callerCt)
    {
        _callerCt = callerCt;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        cts.CancelAfter(CallBudget);
        _ct = cts.Token;
        return cts;
    }

    private async Task<T> Call<T>(string operation, Func<CancellationToken, Task<T>> send)
    {
        try
        {
            return await send(_ct);
        }
        catch (SdkException ex)
        {
            var failure = MaxioErrors.Translate(ex);
            _log.LogWarning("Maxio {Operation} failed: provider status {Status}, answered {Answered}", operation,
                failure.ProviderStatus?.ToString() ?? "none", failure.StatusCode);
            throw failure;
        }
        catch (OperationCanceledException) when (!_callerCt.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not answer in time.");
        }
    }

    private static BillingException Unknown(MaxioFailure f) =>
        new(502, "The outcome of the billing change is unknown; check the subscription before retrying.", f);

    /// <summary>
    /// Sends a write. When the connection fails (or a 2xx cannot be read) the write may have landed:
    /// re-read by the reference sent, answer with what is found, otherwise send once more.
    /// </summary>
    private async Task<T> Write<T>(string operation, Func<CancellationToken, Task<T>> send, Func<Task<T?>> reread)
        where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await Call(operation, send);
            }
            catch (MaxioFailure f) when (f.OutcomeUnknown)
            {
                T? found;
                try { found = await reread(); }
                catch (MaxioFailure) { throw Unknown(f); }
                if (found is not null) return found;
                if (attempt >= 1) throw Unknown(f);
                _log.LogWarning("Maxio {Operation}: outcome unknown and the re-read found nothing; sending once more", operation);
            }
        }
    }

    private async Task ClaimAsync(string key)
    {
        var stale = _time.GetUtcNow().UtcDateTime - ClaimTtl;
        var old = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key && c.CreatedAtUtc < stale, _ct);
        if (old is not null)
        {
            _db.MaxioClaims.Remove(old);
            await _db.SaveChangesAsync(_ct);
        }

        var claim = new MaxioClaim { Key = key, CreatedAtUtc = _time.GetUtcNow().UtcDateTime };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(_ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "The same request is already being processed.");
        }
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
            if (claim is not null)
            {
                _db.MaxioClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Could not release claim {Key}: {Message}", key, ex.Message);
        }
    }

    // ------------------------------------------------------------------ customers / ownership

    private async Task<int?> FindCustomerIdAsync(string reference)
    {
        try
        {
            var r = await ReadCustomerAsync(reference);
            return r.Customer.Id;
        }
        catch (MaxioFailure f) when (f.ProviderStatus == 404)
        {
            return null;
        }
    }

    private Task<CustomerResponse> ReadCustomerAsync(string reference) =>
        Call("ReadCustomerByReference",
            ct => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));

    private async Task<int> EnsureCustomerAsync(string reference)
    {
        var id = await FindCustomerIdAsync(reference);
        if (id is not null) return id.Value;

        var local = reference.Contains('@') ? reference[..reference.IndexOf('@')] : reference;
        var email = reference.Contains('@') ? reference : $"{Regex.Replace(reference, "[^a-z0-9]", "")}@shoppers.invalid";
        try
        {
            var created = await Write("CreateCustomer",
                ct => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: ct),
                async () =>
                {
                    try { return await ReadCustomerAsync(reference); }
                    catch (MaxioFailure f) when (f.ProviderStatus == 404) { return null; }
                });
            return created.Customer.Id ?? throw new BillingException(502, "Maxio answered without a customer id.");
        }
        catch (MaxioFailure f) when (f.ProviderStatus == 422)
        {
            // Another request of the same shopper just made the customer: use it.
            var found = await FindCustomerIdAsync(reference);
            if (found is not null) return found.Value;
            throw;
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadSubscriptionAsync(int id)
    {
        var r = await Call("ReadSubscription",
            ct => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Maxio answered without a subscription.");
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadSubscriptionOrNotFoundAsync(int id)
    {
        try { return await ReadSubscriptionAsync(id); }
        catch (MaxioFailure f) when (f.ProviderStatus == 404) { throw NoSuchSubscription(); }
    }

    private static BillingException NoSuchSubscription() => new(404, "No such subscription.");

    /// <summary>A shopper only ever touches their own subscriptions; anything else is "no such subscription".</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadOwnedAsync(string shopper, int id)
    {
        var customerId = await FindCustomerIdAsync(Reference(shopper));
        if (customerId is null) throw NoSuchSubscription();
        var sub = await ReadSubscriptionOrNotFoundAsync(id);
        if (sub.Customer?.Id != customerId) throw NoSuchSubscription();
        return sub;
    }

    private static string Reference(string shopper) => shopper.Trim().ToLowerInvariant();

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value ?? string.Empty,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PlanId = s.Product?.Id,
        BalanceInCents = s.BalanceInCents,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private static SubscriptionDto ToDto(SubscriptionResponse r) =>
        ToDto(r.Subscription ?? throw new BillingException(502, "Maxio answered without a subscription."));

    private static bool IsState(MaxioAdvancedBilling.Models.Subscription s, params SubscriptionState[] states) =>
        s.State is not null && states.Any(x => s.State == x);

    private static bool IsLive(MaxioAdvancedBilling.Models.Subscription s) =>
        IsState(s, SubscriptionState.Active, SubscriptionState.Trialing);

    private static SubscriptionResponse? Live(MaxioAdvancedBilling.Models.Subscription s) =>
        IsLive(s) ? new SubscriptionResponse { Subscription = s } : null;

    // ------------------------------------------------------------------ plans

    private sealed record OfferedPlan(Product Product, int BrandId, string Brand);

    /// <summary>
    /// The one reader of the set of plans this shop offers: non-archived products whose product family
    /// maps to a brand that still exists in the catalog.
    /// </summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated)> LoadOfferedAsync()
    {
        var brands = (await _brands.ListAsync(_ct)).ToDictionary(b => b.Id, b => b.Brand);
        var plans = new List<OfferedPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var p = page;
            var items = await Call("ListProducts",
                ct => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            if (items.Count == 0) break;
            foreach (var item in items)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null) continue;
                var handle = product.ProductFamily?.Handle;
                var m = handle is null ? null : BrandHandle.Match(handle);
                if (m is null || !m.Success || !int.TryParse(m.Groups[1].Value, out var brandId)) continue;
                if (!brands.TryGetValue(brandId, out var brandName)) continue;
                plans.Add(new OfferedPlan(product, brandId, brandName));
            }
            if (items.Count < PageSize) break;
        }
        return (plans, truncated);
    }

    private async Task<OfferedPlan> RequireOfferedByHandleAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var (plans, truncated) = await LoadOfferedAsync();
        var plan = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan right now.");
        throw new BillingException(404, $"No plan with handle '{handle.Trim()}' is on offer.");
    }

    private static PlanDto ToDto(OfferedPlan p) => new()
    {
        PlanId = p.Product.Id ?? 0,
        Handle = p.Product.Handle ?? string.Empty,
        Name = p.Product.Name ?? string.Empty,
        MonthlyPrice = (p.Product.PriceInCents ?? 0) / 100m,
        BrandId = p.BrandId,
        Brand = p.Brand,
    };

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Begin(ct);
        var (plans, truncated) = await LoadOfferedAsync();
        return new ListPlansResponse { Plans = plans.Select(ToDto).ToList(), Truncated = truncated };
    }

    // ------------------------------------------------------------------ subscribe / read

    public async Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var plan = await RequireOfferedByHandleAsync(planHandle);
        var reference = Reference(shopper);
        var customerId = await EnsureCustomerAsync(reference);

        var key = $"sub:{reference}:{plan.Product.Handle}";
        await ClaimAsync(key);
        try
        {
            var existing = await Call("ListCustomerSubscriptions",
                c => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c));
            if (existing.Any(e => e.Subscription is { } s && s.Product?.Handle == plan.Product.Handle &&
                                  !IsState(s, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate)))
                throw new BillingException(409, "You already have a live subscription to this plan.");

            var site = (await Call("ReadSite", c => _client.Sites.ReadSite(cancellationToken: c))).Site;
            // No card details are sent: the subscription is billed by invoice / remittance.
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var subRef = Guid.NewGuid().ToString("N");
            var created = await Write("CreateSubscription",
                c => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Product.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = subRef,
                        },
                    },
                }, cancellationToken: c),
                async () =>
                {
                    try
                    {
                        return await Call("FindSubscription",
                            c => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = subRef }, cancellationToken: c));
                    }
                    catch (MaxioFailure f) when (f.ProviderStatus == 404) { return null; }
                });
            return ToDto(created);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string shopper, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var sub = await ReadOwnedAsync(shopper, id);
        var dto = ToDto(sub);
        if (sub.BalanceInCents is null)
            throw new BillingException(502, "Maxio did not report the balance of this subscription.");

        var owed = sub.BalanceInCents.Value > 0;
        var finished = owed;
        for (var page = 1; page <= MaxInvoicePages && !owed; page++)
        {
            var p = page;
            var invoices = await Call("ListInvoices",
                c => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = id,
                    Status = InvoiceStatus.Open,
                    Page = p,
                    PerPage = PageSize,
                }, cancellationToken: c));
            foreach (var inv in invoices.Invoices)
            {
                if (inv.SubscriptionId == id && inv.Status == InvoiceStatus.Open &&
                    decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                {
                    owed = true;
                    break;
                }
            }
            if (invoices.Invoices.Count < PageSize) { finished = true; break; }
        }
        if (!owed && !finished)
            throw new BillingException(502, "Too many open invoices to tell whether anything is owed.");
        dto.Paid = !owed;
        return dto;
    }

    // ------------------------------------------------------------------ state changes

    private async Task<SubscriptionDto> TransitionAsync(string shopper, int id, string operation,
        Func<CancellationToken, Task<SubscriptionResponse>> send, Func<MaxioAdvancedBilling.Models.Subscription, bool> isDone)
    {
        await ReadOwnedAsync(shopper, id);
        try
        {
            var r = await Write(operation, send, async () =>
            {
                var s = await ReadSubscriptionAsync(id);
                return isDone(s) ? new SubscriptionResponse { Subscription = s } : null;
            });
            return ToDto(r);
        }
        catch (MaxioFailure f) when (f.ProviderStatus == 422)
        {
            // Refused: the work may already be done (or a concurrent request did it).
            var s = await ReadSubscriptionAsync(id);
            _log.LogWarning("Maxio {Operation} refused on subscription {Id} in state {State}", operation, id, s.State?.Value ?? "?");
            if (isDone(s)) return ToDto(s);
            throw new BillingException(409, f.Message, f);
        }
    }

    public async Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        return await TransitionAsync(shopper, id, "PauseSubscription",
            c => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            s => IsState(s, SubscriptionState.OnHold));
    }

    public async Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        return await TransitionAsync(shopper, id, "ResumeSubscription",
            c => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            IsLive);
    }

    public async Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        return await TransitionAsync(shopper, id, "CancelSubscription",
            c => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            s => IsState(s, SubscriptionState.Canceled));
    }

    public async Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct)
    {
        using var cts = Begin(ct);
        await ReadOwnedAsync(shopper, id);
        var key = $"restart:{id}";
        await ClaimAsync(key);
        try
        {
            return await TransitionAsync(shopper, id, "ReactivateSubscription", c => ReactivateAsync(id, c), IsLive);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    private Task<SubscriptionResponse> ReactivateAsync(int id, CancellationToken c) =>
        _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest
            {
                Resume = Resume.Bool(true),
                // Without this Maxio clears the balance owed at cancellation: debt would be forgiven.
                PreserveBalance = true,
            },
        }, cancellationToken: c);

    public async Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var plan = await RequireOfferedByHandleAsync(planHandle);
        var sub = await ReadOwnedAsync(shopper, id);
        if (sub.Product?.Handle == plan.Product.Handle)
            throw new BillingException(409, "The subscription is already on that plan.");

        var key = $"switch:{id}";
        await ClaimAsync(key);
        try
        {
            Task<SubscriptionResponse> Migrate(CancellationToken c) =>
                _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Product.Handle },
                    },
                }, cancellationToken: c);

            async Task<SubscriptionResponse?> OnNewPlan()
            {
                var s = await ReadSubscriptionAsync(id);
                return s.Product?.Handle == plan.Product.Handle ? new SubscriptionResponse { Subscription = s } : null;
            }

            async Task<SubscriptionResponse?> BackLive() => Live(await ReadSubscriptionAsync(id));

            try
            {
                await Write("MigrateSubscriptionProduct", Migrate, OnNewPlan);
            }
            catch (MaxioFailure f) when (f.ProviderStatus == 422)
            {
                // Maxio only migrates a live subscription. Bring a cancelled or paused one back to a state
                // it accepts, then send the migration once more.
                var current = await ReadSubscriptionAsync(id);
                _log.LogWarning("Maxio refused the plan switch of subscription {Id} in state {State}", id, current.State?.Value ?? "?");
                if (IsState(current, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                    await Write("ReactivateSubscription", c => ReactivateAsync(id, c), BackLive);
                else if (IsState(current, SubscriptionState.OnHold))
                    await Write("ResumeSubscription",
                        c => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                        BackLive);
                else
                    throw new BillingException(409, f.Message, f);

                await Write("MigrateSubscriptionProduct", Migrate, OnNewPlan);
            }

            var final = await ReadSubscriptionAsync(id);
            if (final.Product?.Handle != plan.Product.Handle)
                throw new BillingException(502, "Maxio did not put the subscription on the new plan.");
            return ToDto(final);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageResponse> GetUsageAsync(string shopper, int id, string? date, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var day = ParseDate(date, "date");
        await ReadOwnedAsync(shopper, id);

        var components = await Call("ListSubscriptionComponents",
            c => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c));

        var result = new UsageResponse { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var item in components)
        {
            var component = item.Component;
            if (component?.ComponentId is not { } componentId || component.ArchivedAt is not null) continue;
            if (component.Kind == ComponentKind.EventBasedComponent)
            {
                result.UnsupportedComponents.Add(component.Name ?? componentId.ToString(CultureInfo.InvariantCulture));
                continue;
            }
            if (component.Kind != ComponentKind.MeteredComponent && component.Kind != ComponentKind.PrepaidUsageComponent) continue;

            var entry = new ComponentUsageDto { ComponentId = componentId, Name = component.Name, UnitName = component.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { result.Truncated = true; break; }
                var p = page;
                var usages = await Call("ListUsages",
                    c => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PageSize,
                    }, cancellationToken: c));
                if (usages.Count == 0) break;
                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage?.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var quantity = ReadQuantity(usage.Quantity);
                    entry.Usages.Add(new UsageEntryDto { UsageId = usage.Id, Quantity = quantity, Memo = usage.Memo, RecordedAt = at });
                    entry.TotalQuantity += quantity;
                }
                if (usages.Count < PageSize) break;
            }
            result.Components.Add(entry);
        }
        return result;
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        if (q.TryGetInt(out var i)) return i;
        return 0;
    }

    private static DateOnly ParseDate(string? text, string name)
    {
        if (!string.IsNullOrWhiteSpace(text) &&
            DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        throw new BillingException(400, $"'{name}' must be a real calendar date written yyyy-MM-dd.");
    }

    // ------------------------------------------------------------------ staff: plans

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(400, "The monthly price must be greater than zero, with at most two decimals.");
        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        // The brand must be one of the shop's catalog brands: checked before any call to Maxio.
        var brand = await _brands.GetByIdAsync(brandId, _ct);
        if (brand is null) throw new BillingException(400, $"Brand {brandId} is not in the catalog.");

        var familyHandle = $"eshop-brand-{brandId}";
        var productHandle = $"b{brandId}-{slug}";
        var cents = (long)decimal.Round(monthlyPrice * 100, 0, MidpointRounding.AwayFromZero);

        var familyId = await EnsureFamilyAsync(familyHandle, brand.Brand);
        if (await FindFamilyProductAsync(familyHandle, productHandle, name.Trim()) is not null)
            throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for this brand.");

        var key = $"plan:{productHandle}";
        await ClaimAsync(key);
        try
        {
            var created = await Write("CreateProduct",
                c => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = productHandle,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: c),
                async () =>
                {
                    var existing = await FindFamilyProductAsync(familyHandle, productHandle);
                    return existing is null ? null : new ProductResponse { Product = existing };
                });
            var product = created.Product;
            return new PlanDto
            {
                PlanId = product.Id ?? 0,
                Handle = product.Handle ?? productHandle,
                Name = product.Name ?? name.Trim(),
                MonthlyPrice = (product.PriceInCents ?? cents) / 100m,
                BrandId = brandId,
                Brand = brand.Brand,
            };
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle)
    {
        var families = await Call("ListProductFamilies",
            c => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c));
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.Handle == handle && f.ArchivedAt is null);
    }

    private async Task<int> EnsureFamilyAsync(string handle, string brandName)
    {
        var family = await FindFamilyAsync(handle);
        if (family?.Id is { } existing) return existing;
        try
        {
            var created = await Write("CreateProductFamily",
                c => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle },
                    },
                }, cancellationToken: c),
                async () => { var f = await FindFamilyAsync(handle); return f is null ? null : new ProductFamilyResponse { ProductFamily = f }; });
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio answered without a product family id.");
        }
        catch (MaxioFailure f) when (f.ProviderStatus == 422)
        {
            // The handle is taken: another request just made this brand's family. Use it.
            var again = await FindFamilyAsync(handle);
            if (again?.Id is { } id) return id;
            throw;
        }
    }

    private async Task<Product?> FindFamilyProductAsync(string familyHandle, string productHandle, string? name = null)
    {
        for (var page = 1; ; page++)
        {
            if (page > MaxFamilyProductPages)
                throw new BillingException(503, "The plan catalog is too large to check for a duplicate right now.");
            var p = page;
            var items = await Call("ListProductsForProductFamily",
                c => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
                    Page = p,
                    PerPage = PageSize,
                }, cancellationToken: c));
            foreach (var item in items)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null) continue;
                if (product.Handle == productHandle ||
                    (name is not null && string.Equals(product.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return product;
            }
            if (items.Count < PageSize) return null;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        using var cts = Begin(ct);
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "The currency must be a three-letter ISO code.");
        if (price <= 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "The price must be greater than zero, with at most two decimals.");
        var code = currency.Trim().ToUpperInvariant();

        var (plans, truncated) = await LoadOfferedAsync();
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId);
        if (plan is null)
        {
            if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan right now.");
            throw new BillingException(404, $"No plan {planId} is on offer.");
        }

        var site = (await Call("ReadSite", c => _client.Sites.ReadSite(cancellationToken: c))).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the site's primary currency; the plan's own price is in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Any(x => string.Equals(x, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(400, $"{code} is not a currency this shop can price in.");

        var pricePointId = plan.Product.DefaultProductPricePointId
            ?? throw new BillingException(502, "Maxio reported no default price point for the plan.");

        async Task<ProductPricePoint> ReadPricePoint() => (await Call("ReadProductPricePoint",
            c => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: c))).PricePoint;

        CurrencyPrice? Existing(ProductPricePoint pp) =>
            pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase));

        async Task<CurrencyPricesResponse?> IsSet() =>
            Existing(await ReadPricePoint()) is { } e && e.Price == (double)price ? new CurrencyPricesResponse { CurrencyPrices = [e] } : null;

        Task<CurrencyPricesResponse> Update(int currencyPriceId, CancellationToken c) =>
            _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }],
                },
            }, cancellationToken: c);

        var point = await ReadPricePoint();
        if (point.UseSiteExchangeRate == true)
            throw new BillingException(409, "This plan converts its price with the site exchange rate; it has no fixed currency prices.");

        var key = $"ccy:{planId}:{code}";
        await ClaimAsync(key);
        try
        {
            if (Existing(point)?.Id is { } existingId)
            {
                await Write("UpdateProductCurrencyPrices", c => Update(existingId, c), IsSet);
            }
            else
            {
                await Write("CreateProductCurrencyPrices",
                    c => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice { Currency = code, Price = CreatePriceUnits(price), Role = CurrencyPriceRole.Baseline },
                            ],
                        },
                    }, cancellationToken: c),
                    async () => Existing(await ReadPricePoint()) is { } e ? new CurrencyPricesResponse { CurrencyPrices = [e] } : null);

                // Create takes a whole number; set the exact price afterwards when it differs.
                var made = Existing(await ReadPricePoint());
                if (made?.Id is { } madeId && made.Price != (double)price)
                    await Write("UpdateProductCurrencyPrices", c => Update(madeId, c), IsSet);
            }

            var settled = Existing(await ReadPricePoint());
            return new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = code,
                Price = settled?.Price is { } sp ? (decimal)sp : price,
            };
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    /// <summary>The unit the create call takes for <c>price</c>; settled against the sandbox.</summary>
    private static int CreatePriceUnits(decimal price) => (int)decimal.Round(price, 0, MidpointRounding.AwayFromZero);

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        using var cts = Begin(ct);
        var day = ParseDate(date, "date");
        var sub = await ReadSubscriptionOrNotFoundAsync(id);
        if (!IsState(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed on a date.");
        if (sub.CurrentPeriodEndsAt is not { } periodEnd)
            throw new BillingException(502, "Maxio did not report when the current period ends.");
        if (day <= DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new BillingException(400, "The next billing date must be in the future.");

        // A bare date means noon in the site's time zone; keep the time of day and offset of the current
        // period end so the subscriber is billed on the chosen date.
        var next = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(periodEnd.TimeOfDay)), periodEnd.Offset);

        var key = $"nbd:{id}";
        await ClaimAsync(key);
        try
        {
            await Write("UpdateSubscription",
                c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = next } },
                }, cancellationToken: c),
                async () =>
                {
                    var s = await ReadSubscriptionAsync(id);
                    return SameDay(s, day) ? new SubscriptionResponse { Subscription = s } : null;
                });
            var final = await ReadSubscriptionAsync(id);
            if (!SameDay(final, day))
                throw new BillingException(502, "Maxio did not move the next billing date as asked.");
            return ToDto(final);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    private static bool SameDay(MaxioAdvancedBilling.Models.Subscription s, DateOnly day) =>
        s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;
}
