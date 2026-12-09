using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MaxioCustomer = MaxioAdvancedBilling.Models.Customer;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (the system of record).
/// A plan is a Maxio product; a shopper is a Maxio customer whose reference is the normalized JWT username.
/// </summary>
public sealed partial class MaxioBilling
{
    private const int MaxPages = 50;
    private const int PageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private const string BrandTag = "brand:";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly MaxioClaims _claims;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, MaxioClaims claims,
        IMemoryCache cache, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _brands = brands;
        _claims = claims;
        _cache = cache;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) => RunAsync(async t =>
    {
        var (plans, truncated) = await OfferedPlansAsync(t);
        return new PlanListResponse(plans.Select(p => p.Dto).ToList(), truncated);
    }, ct);

    private sealed record Offered(MaxioProduct Product, PlanDto Dto);

    /// <summary>The plans this shop offers: non-archived Maxio products tagged with an existing catalog brand.</summary>
    private async Task<(List<Offered> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var plans = new List<Offered>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            foreach (var item in items)
            {
                var p = item.Product;
                if (p.ArchivedAt is not null) continue;
                if (p.Id is null || string.IsNullOrEmpty(p.Handle)) continue;
                if (!TryParseBrand(p.AccountingCode, out var brandId) || !brands.TryGetValue(brandId, out var brandName)) continue;
                plans.Add(new Offered(p, ToPlan(p, brandId, brandName)));
            }
            if (items.Count < PageSize) return (plans, false);
        }
        return (plans, true);
    }

    private static bool TryParseBrand(string? accountingCode, out int brandId)
    {
        brandId = 0;
        return accountingCode is not null
            && accountingCode.StartsWith(BrandTag, StringComparison.Ordinal)
            && int.TryParse(accountingCode.AsSpan(BrandTag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out brandId);
    }

    private static PlanDto ToPlan(MaxioProduct p, int brandId, string brand) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, brandId, brand);

    private async Task<Offered> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new MaxioProblem(400, "A plan handle is required.");
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var found = plans.FirstOrDefault(p => string.Equals(p.Dto.Handle, handle.Trim(), StringComparison.Ordinal));
        if (found is not null) return found;
        if (truncated) throw new MaxioProblem(502, "The plan catalog is too large to check the plan right now.");
        throw new MaxioProblem(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => RunAsync(async t =>
    {
        var shopper = ShopperReference(user);
        var plan = await RequireOfferedAsync(planHandle, t);
        var key = $"sub:{shopper}:{plan.Dto.Handle}";
        var created = await ClaimedAsync(key, plan.Dto.Handle, t,
            create: async (reference, t2) =>
            {
                var customerId = await EnsureCustomerAsync(shopper, t2);
                var site = await GetSiteAsync(t2);
                var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Dto.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: t2);
                return response.Subscription?.Id ?? throw new MaxioProblem(502, "The billing system did not return the new subscription.");
            },
            reconcile: async (reference, t2) => (await FindByReferenceAsync(reference, t2))?.Id,
            // A refusal because the subscription already exists (an earlier attempt landed): re-read by our reference.
            recoverRefusal: async (reference, t2) => (await FindByReferenceAsync(reference, t2))?.Id);

        // Whoever got the claim, everyone returns the same live subscription.
        MaxioSubscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(created, t);
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            await _claims.ReleaseAsync(key);
            throw new MaxioProblem(409, "The earlier subscription no longer exists; please try again.");
        }
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new MaxioProblem(409, "You already have a cancelled subscription to this plan; restart it instead.");
        return await ToDtoAsync(sub, t);
    }, ct);

    private async Task<int> EnsureCustomerAsync(string reference, CancellationToken ct)
    {
        var existing = await ReadCustomerOrNullAsync(reference, ct);
        if (existing?.Id is int id) return id;
        var at = reference.IndexOf('@');
        if (at <= 0)
            throw new MaxioProblem(422, "Your account has no email address, so a billing customer cannot be created.");
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = reference[..at],
                        LastName = "Shopper",
                        Email = reference,
                        Reference = reference,
                    }
                }
            }, cancellationToken: ct);
            return created.Customer.Id ?? throw new MaxioProblem(502, "The billing system did not return the customer.");
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            // Refused because it already exists, or the outcome is unknown: re-read by the reference we sent.
            var again = await ReadCustomerOrNullAsync(reference, ReconcileToken());
            if (again?.Id is int found) return found;
            throw;
        }
    }

    private async Task<MaxioCustomer?> ReadCustomerOrNullAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioSubscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<FindSubscriptionError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // --------------------------------------------------------- read / states

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
        await ToDtoAsync(await OwnedAsync(user, id, t), t), ct);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var s = await OwnedAsync(user, id, t);
        if (s.State == SubscriptionState.OnHold) return await ToDtoAsync(s, t);
        if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired)
            throw new MaxioProblem(409, "A cancelled subscription cannot be paused.");
        s = await StateWriteAsync(id, async () => (await _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, cancellationToken: t)).Subscription,
            x => x.State == SubscriptionState.OnHold, t);
        return await ToDtoAsync(s, t);
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var s = await OwnedAsync(user, id, t);
        if (s.State != SubscriptionState.OnHold)
            throw new MaxioProblem(409, "The subscription is not paused.");
        s = await StateWriteAsync(id, async () => (await _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
            x => x.State != SubscriptionState.OnHold, t);
        return await ToDtoAsync(s, t);
    }, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var s = await OwnedAsync(user, id, t);
        if (s.State == SubscriptionState.Canceled) return await ToDtoAsync(s, t);
        s = await StateWriteAsync(id, async () => (await _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions { CancellationMessage = "Cancelled by the shopper" } }
            }, cancellationToken: t)).Subscription,
            x => x.State == SubscriptionState.Canceled, t);
        return await ToDtoAsync(s, t);
    }, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var s = await OwnedAsync(user, id, t);
        if (s.State != SubscriptionState.Canceled)
            throw new MaxioProblem(409, "Only a cancelled subscription can be restarted.");
        // PreserveBalance: cancelling and restarting must not wipe out money the shopper owes.
        s = await StateWriteAsync(id, async () => (await _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: t)).Subscription,
            x => x.State != SubscriptionState.Canceled, t);
        return await ToDtoAsync(s, t);
    }, ct);

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct) => RunAsync(async t =>
    {
        var s = await OwnedAsync(user, id, t);
        var target = await RequireOfferedAsync(planHandle, t);
        var handle = target.Dto.Handle;
        if (string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal)) return await ToDtoAsync(s, t);
        var state = s.State;
        s = await StateWriteAsync(id, async () =>
        {
            if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
            {
                return (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                    }
                }, cancellationToken: t)).Subscription;
            }
            // Any other state (cancelled, on hold, past due ...): an immediate product change.
            return (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, cancellationToken: t)).Subscription;
        }, x => string.Equals(x.Product?.Handle, handle, StringComparison.Ordinal), t);
        if (!string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal))
            s = await ReadSubscriptionAsync(id, t);
        if (!string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal))
            throw new MaxioProblem(409, "The billing system did not move the subscription to the new plan.");
        return await ToDtoAsync(s, t);
    }, ct);

    /// <summary>
    /// Runs a state-changing write. When the connection fails after Maxio may have acted, the outcome is
    /// settled right here by re-reading the subscription instead of reporting a failure.
    /// </summary>
    private async Task<MaxioSubscription> StateWriteAsync(int id, Func<Task<MaxioSubscription?>> write,
        Func<MaxioSubscription, bool> reached, CancellationToken ct)
    {
        try
        {
            return await write() ?? await ReadSubscriptionAsync(id, ct);
        }
        catch (SdkConnectionException)
        {
            try
            {
                var current = await ReadSubscriptionAsync(id, ReconcileToken());
                if (reached(current)) return current;
            }
            catch (SdkException)
            {
                // the re-read failed too: still unknown
            }
            throw new MaxioProblem(502, "The billing system did not confirm the change; check the subscription before trying again.");
        }
    }

    private async Task<MaxioSubscription> OwnedAsync(string user, int id, CancellationToken ct)
    {
        MaxioSubscription s;
        try
        {
            s = await ReadSubscriptionAsync(id, ct);
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MaxioProblem(404, "Subscription not found.");
        }
        // Someone else's subscription answers exactly like a missing one.
        if (!string.Equals(s.Customer?.Reference, ShopperReference(user), StringComparison.OrdinalIgnoreCase))
            throw new MaxioProblem(404, "Subscription not found.");
        return s;
    }

    private async Task<MaxioSubscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new MaxioProblem(502, "The billing system returned no subscription.");
    }

    private async Task<SubscriptionDto> ToDtoAsync(MaxioSubscription s, CancellationToken ct)
    {
        var paid = await IsPaidAsync(s, ct);
        var balance = Math.Max(s.BalanceInCents ?? 0, 0) / 100m;
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Id, s.Product?.Handle, s.Product?.Name,
            paid, balance, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    /// <summary>
    /// Paid means the shopper owes nothing: no outstanding balance, no dunning state, and (on Relationship
    /// Invoicing sites) no open invoice with an amount due.
    /// </summary>
    private async Task<bool> IsPaidAsync(MaxioSubscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null)
            throw new MaxioProblem(502, "The billing system did not report the subscription balance.");
        if (s.BalanceInCents > 0) return false;
        var st = s.State;
        if (st == SubscriptionState.PastDue || st == SubscriptionState.Unpaid || st == SubscriptionState.SoftFailure) return false;
        var site = await GetSiteAsync(ct);
        if (site.RelationshipInvoicingEnabled == true && s.Id is int sid)
        {
            var invoices = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sid,
                Status = InvoiceStatus.Open,
                PerPage = PageSize,
            }, cancellationToken: ct);
            foreach (var inv in invoices.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
        }
        return true;
    }

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio:site", out Site? cached) && cached is not null) return cached;
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        _cache.Set("maxio:site", site, TimeSpan.FromMinutes(5));
        return site;
    }

    // ----------------------------------------------------------------- usage

    public Task<UsageDayDto> UsageAsync(string user, int id, DateOnly date, CancellationToken ct) => RunAsync(async t =>
    {
        await OwnedAsync(user, id, t);
        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        var metered = comps.Select(c => c.Component)
            .Where(c => c is { ComponentId: not null, ArchivedAt: null } && c.Kind == ComponentKind.MeteredComponent)
            .ToList();
        // Widen the window: the day boundary depends on the site's zone, so filter on the day each record carries.
        var since = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(date.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var rows = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: t);
                foreach (var row in rows)
                {
                    var u = row.Usage;
                    if (u.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != date) continue;
                    entries.Add(new UsageEntryDto(u.Id, at, ParseQuantity(u.Quantity), u.Memo));
                }
                if (rows.Count < PageSize) { truncated = false; break; }
            }
            result.Add(new ComponentUsageDto(comp!.ComponentId!.Value, comp.ComponentHandle, comp.Name, comp.UnitName,
                entries.Sum(e => e.Quantity), truncated, entries));
        }
        return new UsageDayDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }, ct);

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}
