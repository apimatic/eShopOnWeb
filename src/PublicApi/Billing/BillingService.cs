using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;
using Err = MaxioAdvancedBilling.Errors;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Billing use cases; Maxio is the system of record, nothing about subscriptions is stored locally.</summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 20;
    private const string FamilyPrefix = "eshop-brand-";

    // One in-process gate per intent so two identical concurrent requests produce one Maxio write.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    private async Task<IDisposable> GateAsync(string key, CancellationToken ct)
    {
        var sem = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        return new Releaser(sem);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _s;
        public Releaser(SemaphoreSlim s) => _s = s;
        public void Dispose() => _s.Release();
    }

    private static string? Reason(ErrorListResponse1? l) => MaxioReason.From(l);

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Truncated)> ListAllProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        bool truncated = false;
        for (int page = 1; page <= MaxPlanPages; page++)
        {
            var p = page;
            var items = await MaxioErrors.Run(_logger, "ListProducts", () => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            all.AddRange(items.Select(i => i.Product).Where(x => x != null)!);
            if (items.Count < PageSize) break;
            if (page == MaxPlanPages) truncated = true;
        }
        return (all, truncated);
    }

    private static bool IsOffered(Product p) => p.ArchivedAt == null && p.RequireCreditCard != true;

    private async Task<PlanDto> ToPlanAsync(Product p, CancellationToken ct)
    {
        int? brandId = null;
        var h = p.ProductFamily?.Handle;
        if (h != null && h.StartsWith(FamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(h[FamilyPrefix.Length..], out var id)) brandId = id;
        string? brand = null;
        if (brandId.HasValue) brand = (await _brands.GetByIdAsync(brandId.Value, ct))?.Brand;
        return new PlanDto
        {
            Id = p.Id ?? 0, Handle = p.Handle, Name = p.Name, MonthlyPriceInCents = p.PriceInCents,
            BrandId = brandId, Brand = brand
        };
    }

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ListAllProductsAsync(ct);
        var result = new PlanListDto { Truncated = truncated };
        foreach (var p in products.Where(IsOffered)) result.Plans.Add(await ToPlanAsync(p, ct));
        return result;
    }

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw BillingException.BadRequest("A plan handle is required.");
        var (products, _) = await ListAllProductsAsync(ct);
        var p = products.FirstOrDefault(x => string.Equals(x.Handle, handle, StringComparison.Ordinal));
        if (p == null || !IsOffered(p)) throw BillingException.NotFound($"Plan '{handle}' is not available for subscription.");
        return p;
    }

    private async Task<Product> RequireOfferedPlanByIdAsync(int planId, CancellationToken ct)
    {
        var (products, _) = await ListAllProductsAsync(ct);
        var p = products.FirstOrDefault(x => x.Id == planId);
        if (p == null || !IsOffered(p)) throw BillingException.NotFound($"Plan {planId} does not exist or is not offered.");
        return p;
    }

    // -------------------------------------------------------- subscriptions

    private async Task<Subscription> ReadOwnedAsync(int id, string caller, CancellationToken ct)
    {
        Subscription? s;
        try
        {
            s = (await MaxioErrors.Run(_logger, "ReadSubscription", () => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            throw BillingException.NotFound($"Subscription {id} was not found.");
        }
        if (s == null || !string.Equals(s.Customer?.Reference, caller, StringComparison.Ordinal))
            throw BillingException.NotFound($"Subscription {id} was not found.");
        return s;
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await MaxioErrors.Run(_logger, "ReadSubscription", () => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription
                ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            throw BillingException.NotFound($"Subscription {id} was not found.");
        }
    }

    private async Task<bool> IsRelationshipInvoicingAsync(CancellationToken ct)
    {
        var site = await MaxioErrors.Run(_logger, "ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct));
        return site.Site.RelationshipInvoicingEnabled == true;
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct, string? note = null)
    {
        bool conservative = false;
        bool paid = s.BalanceInCents.HasValue && s.BalanceInCents.Value <= 0;
        if (paid && await IsRelationshipInvoicingAsync(ct))
        {
            for (int page = 1; page <= MaxInvoicePages; page++)
            {
                var pg = page;
                var inv = await MaxioErrors.Run(_logger, "ListInvoices", () => _client.Invoices.ListInvoices(
                    new Req.Invoices.ListInvoicesRequest
                    {
                        SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = pg, PerPage = PageSize
                    }, cancellationToken: ct));
                foreach (var i in inv.Invoices)
                {
                    if (!decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0)
                        paid = false;
                }
                if (inv.Invoices.Count < PageSize) break;
                if (page == MaxInvoicePages) { conservative = true; paid = false; }
            }
        }
        return new SubscriptionDto
        {
            Id = s.Id ?? 0, State = s.State?.Value, PlanHandle = s.Product?.Handle, PlanName = s.Product?.Name,
            Paid = paid, PaidIsConservative = conservative, BalanceInCents = s.BalanceInCents,
            NextBillingAt = s.CurrentPeriodEndsAt, CanceledAt = s.CanceledAt, Note = note
        };
    }

    private async Task<Customer> GetOrCreateCustomerAsync(string caller, CancellationToken ct)
    {
        Customer? found = await FindCustomerAsync(caller, ct);
        if (found != null) return found;
        if (!caller.Contains('@'))
            throw BillingException.Unprocessable("Your account identity is not an email address, so a billing customer cannot be created.");
        var local = caller[..caller.IndexOf('@')];
        try
        {
            var created = await MaxioErrors.Run<CustomerResponse, Err.CreateCustomerError>(
                _logger, "CreateCustomer",
                () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper", Email = caller, Reference = caller
                        }
                    }
                }, cancellationToken: ct), null);
            return created.Customer;
        }
        catch (BillingException)
        {
            // Outcome may be ambiguous (or a concurrent create won): settle by re-reading by reference.
            found = await FindCustomerAsync(caller, ct);
            if (found != null) return found;
            throw;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string caller, CancellationToken ct)
    {
        try
        {
            return (await MaxioErrors.Run(_logger, "ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct))).Customer;
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(string caller, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        using var _ = await GateAsync($"subscribe:{caller}:{plan.Handle}", ct);

        var customer = await GetOrCreateCustomerAsync(caller, ct);

        // The shopper may hold several plans, but a second subscribe to a live plan is the same intent.
        var existing = await MaxioErrors.Run(_logger, "ListCustomerSubscriptions", () => _client.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customer.Id ?? 0 }, cancellationToken: ct));
        var live = existing.Select(e => e.Subscription).FirstOrDefault(x => x != null
            && x.Product?.Handle == plan.Handle
            && x.State?.Value is not ("canceled" or "expired" or "failed_to_create"));
        if (live != null) return await ToDtoAsync(await ReadAsync(live.Id ?? 0, ct), ct);

        bool ri = await IsRelationshipInvoicingAsync(ct);
        string token = "eshop-" + Guid.NewGuid().ToString("N");
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = plan.Handle, CustomerId = customer.Id,
                PaymentCollectionMethod = ri ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                Reference = token
            }
        };
        Subscription created;
        try
        {
            created = (await MaxioErrors.Run<SubscriptionResponse, Err.CreateSubscriptionError>(
                _logger, "CreateSubscription",
                () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = body }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null)).Subscription
                ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (BillingException e) when (e.StatusCode >= 500)
        {
            // Unknown outcome: the write may have landed. Settle by re-reading with our per-attempt reference.
            var settled = await TryFindByReferenceAsync(token, ct);
            if (settled == null) throw;
            created = settled;
        }
        return await ToDtoAsync(created, ct);
    }

    private async Task<Subscription?> TryFindByReferenceAsync(string token, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.FindSubscription(
                new Req.Subscriptions.FindSubscriptionRequest { Reference = token }, cancellationToken: ct)).Subscription;
        }
        catch (Exception e) when (e is ApiException or SdkException)
        {
            return null;
        }
    }

    public async Task<SubscriptionDto> GetAsync(string caller, int id, CancellationToken ct) =>
        await ToDtoAsync(await ReadOwnedAsync(id, caller, ct), ct);

    // ----------------------------------------------------- pause / resume etc.

    public async Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(id, caller, ct);
        using var _ = await GateAsync($"state:{id}", ct);
        if (s.State?.Value == "on_hold") return await ToDtoAsync(s, ct, "already paused");
        if (s.State?.Value is not ("active" or "trialing" or "past_due" or "soft_failure"))
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' cannot be paused.");
        var r = await StateWriteAsync<Err.PauseSubscriptionError>("PauseSubscription", id, "on_hold",
            () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null, ct);
        return await ToDtoAsync(r, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(id, caller, ct);
        using var _ = await GateAsync($"state:{id}", ct);
        if (s.State?.Value is "active" or "trialing") return await ToDtoAsync(s, ct, "already active");
        if (s.State?.Value != "on_hold")
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' cannot be resumed; only a paused one can.");
        var r = await StateWriteAsync<Err.ResumeSubscriptionError>("ResumeSubscription", id, "active",
            () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null, ct);
        return await ToDtoAsync(r, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(id, caller, ct);
        using var _ = await GateAsync($"state:{id}", ct);
        if (s.State?.Value == "canceled") return await ToDtoAsync(s, ct, "already canceled");
        var r = await StateWriteAsync<Err.CancelSubscriptionError>("CancelSubscription", id, "canceled",
            () => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var a) && a.TryGetErrorListResponse1(out var l) ? Reason(l) : null, ct);
        return await ToDtoAsync(r, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(id, caller, ct);
        using var _ = await GateAsync($"state:{id}", ct);
        if (s.State?.Value is "active" or "trialing") return await ToDtoAsync(s, ct, "already active");
        if (s.State?.Value is not ("canceled" or "unpaid" or "trial_ended"))
            throw BillingException.Conflict($"Only a canceled subscription can be restarted; this one is '{s.State?.Value}'.");
        var r = await ReactivateAsync(id, ct);
        return await ToDtoAsync(r, ct);
    }

    private Task<Subscription> ReactivateAsync(int id, CancellationToken ct) =>
        StateWriteAsync<Err.ReactivateSubscriptionError>("ReactivateSubscription", id, null,
            () => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, IncludeTrial = false }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null, ct);

    /// <summary>
    /// A state-changing write. If the connection fails after Maxio may have acted (5xx/timeout), settle the
    /// outcome by re-reading the subscription before answering.
    /// </summary>
    private async Task<Subscription> StateWriteAsync<TError>(string op, int id, string? expectedState,
        Func<Task<SubscriptionResponse>> call, Func<TError, string?> reason, CancellationToken ct)
        where TError : MaxioAdvancedBilling.Core.ErrorResponse.ApiError
    {
        try
        {
            return (await MaxioErrors.Run(_logger, op, call, reason)).Subscription
                ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (BillingException e) when (e.StatusCode >= 500)
        {
            var now = await ReadAsync(id, ct);
            if (expectedState != null ? now.State?.Value == expectedState : now.State?.Value is "active" or "trialing") return now;
            throw;
        }
    }

    // ---------------------------------------------------------- switch plan

    public async Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken ct)
    {
        await ReadOwnedAsync(id, caller, ct);
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        using var _ = await GateAsync($"state:{id}", ct);
        var s = await ReadAsync(id, ct);
        string state = s.State?.Value ?? "";
        if (s.Product?.Handle == plan.Handle && (state is "active" or "trialing"))
            throw BillingException.Conflict("The subscription is already on that plan.");

        switch (state)
        {
            case "active" or "trialing":
                await MigrateAsync(id, plan.Handle!, ct);
                break;
            case "on_hold":
                await StateWriteAsync<Err.ResumeSubscriptionError>("ResumeSubscription", id, "active",
                    () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null, ct);
                await MigrateAsync(id, plan.Handle!, ct);
                break;
            case "canceled" or "unpaid" or "trial_ended":
                if (s.Product?.Handle != plan.Handle)
                {
                    try
                    {
                        await MaxioErrors.Run<SubscriptionResponse, Err.UpdateSubscriptionError>(_logger, "UpdateSubscription",
                            () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest
                                {
                                    Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false }
                                }
                            }, cancellationToken: ct),
                            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null);
                        await ReactivateAsync(id, ct);
                    }
                    catch (BillingException e) when (e.StatusCode is 422 or 409)
                    {
                        // Maxio refused: reactivate first (if not already), then migrate.
                        var cur = await ReadAsync(id, ct);
                        if (cur.State?.Value is not ("active" or "trialing")) await ReactivateAsync(id, ct);
                        await MigrateAsync(id, plan.Handle!, ct);
                    }
                }
                else
                {
                    await ReactivateAsync(id, ct);
                }
                break;
            default:
                throw BillingException.Conflict($"A subscription in state '{state}' cannot be switched to another plan.");
        }

        var final = await ReadAsync(id, ct);
        if (final.Product?.Handle != plan.Handle || final.State?.Value is not ("active" or "trialing"))
            throw BillingException.Conflict(
                $"The subscription is now '{final.State?.Value}' on plan '{final.Product?.Handle}', not active on '{plan.Handle}'.");
        return await ToDtoAsync(final, ct);
    }

    private Task MigrateAsync(int id, string handle, CancellationToken ct) =>
        MaxioErrors.Run<SubscriptionResponse, Err.MigrateSubscriptionProductError>(_logger, "MigrateSubscriptionProduct",
            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null);

    // ----------------------------------------------------------------- usage

    public async Task<UsageForDayDto> UsageForDayAsync(string caller, int id, string? dateText, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw BillingException.BadRequest("Query parameter 'date' is required and must be formatted YYYY-MM-DD.");
        var s = await ReadOwnedAsync(id, caller, ct);

        // Day boundaries in the site's offset, which the subscription's own timestamps carry.
        var offset = s.CreatedAt?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(date, offset);
        var end = start.AddDays(1);

        var comps = await MaxioErrors.Run(_logger, "ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var result = new UsageForDayDto { SubscriptionId = id, Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var c in comps.Select(x => x.Component).Where(x => x?.Kind?.Value == "metered_component" && x.ComponentId.HasValue))
        {
            var dto = new ComponentUsageDto { ComponentId = c!.ComponentId!.Value, Name = c.Name, UnitName = c.UnitName };
            for (int page = 1; page <= MaxUsagePages; page++)
            {
                var pg = page;
                var usages = await MaxioErrors.Run(_logger, "ListUsages", () => _client.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id, ComponentId = dto.ComponentId,
                        SinceDate = start, UntilDate = end, Page = pg, PerPage = PageSize
                    }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // until_date is inclusive of midnight: keep only records inside [start, end).
                    if (u.CreatedAt is not { } at || at < start || at >= end) continue;
                    decimal q = 0;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetString(out var qs)) decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out q);
                        else if (u.Quantity.TryGetInt(out var qi)) q = qi;
                    }
                    dto.Total += q;
                    dto.Entries.Add(new UsageEntryDto { Id = u.Id, CreatedAt = u.CreatedAt, Quantity = q, Memo = u.Memo });
                }
                if (usages.Count < PageSize) break;
                if (page == MaxUsagePages) { dto.Truncated = true; result.Truncated = true; }
            }
            result.Components.Add(dto);
        }
        return result;
    }

    // ----------------------------------------------------------------- staff

    private static string Slug(string s) =>
        Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || Slug(name).Length == 0) throw BillingException.BadRequest("Plan name is required.");
        if (monthlyPrice is not > 0m || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value || monthlyPrice > 1_000_000_000m)
            throw BillingException.BadRequest("Monthly price must be a positive amount with at most 2 decimals.");
        if (brandId is null) throw BillingException.BadRequest("A brand id is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, ct)
            ?? throw BillingException.Unprocessable($"Brand {brandId.Value} is not in the shop catalog.");

        string familyHandle = FamilyPrefix + brand.Id;
        string handle = $"{familyHandle}-{Slug(name)}";
        long cents = (long)decimal.Round(monthlyPrice.Value * 100m);

        using var _ = await GateAsync($"plan:{handle}", ct);

        var existing = await TryReadProductByHandleAsync(handle, ct);
        if (existing != null)
        {
            if (existing.PriceInCents == cents) return await ToPlanAsync(existing, ct);
            throw BillingException.Conflict($"A plan named '{name}' already exists for this brand with a different price.");
        }

        await EnsureFamilyAsync(brand, familyHandle, ct);

        try
        {
            var created = await MaxioErrors.Run<ProductResponse, Err.CreateProductError>(_logger, "CreateProduct",
                () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(), Description = name.Trim(), Handle = handle,
                            PriceInCents = cents, Interval = 1, IntervalUnit = IntervalUnit.Month, RequireCreditCard = false
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null);
            return await ToPlanAsync(created.Product, ct);
        }
        catch (BillingException e) when (e.StatusCode != 400)
        {
            var settled = await TryReadProductByHandleAsync(handle, ct);
            if (settled != null && settled.PriceInCents == cents) return await ToPlanAsync(settled, ct);
            throw;
        }
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await MaxioErrors.Run(_logger, "ReadProductByHandle", () => _client.Products.ReadProductByHandle(
                new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product;
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task EnsureFamilyAsync(CatalogBrand brand, string familyHandle, CancellationToken ct)
    {
        async Task<bool> ExistsAsync()
        {
            var fams = await MaxioErrors.Run(_logger, "ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(
                new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Any(f => f.ProductFamily?.Handle == familyHandle);
        }
        if (await ExistsAsync()) return;
        try
        {
            await MaxioErrors.Run<ProductFamilyResponse, Err.CreateProductFamilyError>(_logger, "CreateProductFamily",
                () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null);
        }
        catch (BillingException)
        {
            if (!await ExistsAsync()) throw;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw BillingException.BadRequest("A 3-letter currency code is required.");
        if (price is not > 0m) throw BillingException.BadRequest("Price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        var plan = await RequireOfferedPlanByIdAsync(planId, ct);
        var site = (await MaxioErrors.Run(_logger, "ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw BillingException.Unprocessable(
                $"Currency {currency} is not enabled on the billing site as an additional currency (enabled: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}).");
        int ppId = plan.DefaultProductPricePointId ?? throw BillingException.Conflict("The plan has no default price point.");

        using var _ = await GateAsync($"currency:{planId}:{currency}", ct);
        var pp = await ReadPricePointAsync(planId, ppId, ct);
        if (pp.TrialPriceInCents != null || pp.InitialChargeInCents != null)
            throw BillingException.Conflict("The plan has trial or setup pricing, which currency pricing here does not support.");
        var row = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        if (row?.Id is { } rowId)
        {
            await MaxioErrors.Run<CurrencyPricesResponse, Err.UpdateProductCurrencyPricesError>(_logger, "UpdateProductCurrencyPrices",
                () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = rowId, Price = (double)price.Value } }
                    }
                }, cancellationToken: ct), null);
        }
        else
        {
            if (decimal.Truncate(price.Value) != price.Value)
                throw BillingException.Unprocessable("A new currency price must be a whole number of currency units.");
            await MaxioErrors.Run<CurrencyPricesResponse, Err.CreateProductCurrencyPricesError>(_logger, "CreateProductCurrencyPrices",
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: ct), null);
        }

        var after = await ReadPricePointAsync(planId, ppId, ct);
        var set = after.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(502, "The currency price was not found after saving.");
        return new CurrencyPriceDto { PlanId = planId, Currency = set.Currency, Price = set.Price, FormattedPrice = set.FormattedPrice };
    }

    private async Task<ProductPricePoint> ReadPricePointAsync(int planId, int ppId, CancellationToken ct) =>
        (await MaxioErrors.Run(_logger, "ReadProductPricePoint", () => _client.ProductPricePoints.ReadProductPricePoint(
            new Req.ProductPricePoints.ReadProductPricePointRequest { ProductId = planId, PricePointId = ppId, CurrencyPrices = true },
            cancellationToken: ct))).PricePoint;

    public async Task<NextBillingDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw BillingException.BadRequest("A date formatted YYYY-MM-DD is required.");
        var s = await ReadAsync(id, ct);
        string state = s.State?.Value ?? "";
        if (state is not ("active" or "trialing" or "past_due"))
            throw BillingException.Conflict($"The subscriber is not billed while the subscription is '{state}'.");
        var basis = s.CurrentPeriodEndsAt ?? s.NextAssessmentAt ?? throw BillingException.Conflict("The subscription has no billing period to move.");
        var target = new DateTimeOffset(date.Year, date.Month, date.Day, basis.Hour, basis.Minute, basis.Second, basis.Offset);
        if (target <= DateTimeOffset.UtcNow) throw BillingException.Unprocessable("The next billing date must be in the future.");

        using var _ = await GateAsync($"state:{id}", ct);
        try
        {
            await MaxioErrors.Run<SubscriptionResponse, Err.UpdateSubscriptionError>(_logger, "UpdateSubscription",
                () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : null);
        }
        catch (BillingException e) when (e.StatusCode >= 500)
        {
            // unknown outcome: settled by the re-read below
            _logger.LogWarning("Next billing date write outcome unknown; re-reading subscription {Id}", id);
        }
        var after = await ReadAsync(id, ct);
        var next = after.CurrentPeriodEndsAt;
        if (next == null || next.Value.Date != date.Date)
            throw new BillingException(502, $"The billing system did not apply the new date (it reports {next:yyyy-MM-dd}).");
        return new NextBillingDto { SubscriptionId = id, NextBillingAt = next };
    }
}
