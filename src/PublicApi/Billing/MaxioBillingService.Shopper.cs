using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit, int? BrandId);

public record SubscriptionDto(int SubscriptionId, string? PlanHandle, string? PlanName, string? State, bool Paid, long BalanceInCents, DateTimeOffset? NextBillingDate);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components);

public partial class MaxioBillingService
{
    // ---------------------------------------------------------------- plans

    private async Task<List<Product>> OfferedProducts(CancellationToken ct)
    {
        var all = await ReadAll<ProductResponse>((p, t) => _client.Products.ListProducts(
            new ListProductsRequest { Page = p, PerPage = PerPage }, null, t), "The plan list", ct);
        return all.Select(r => r.Product)
            .Where(p => p.ArchivedAt == null && p.RequireCreditCard != true && p.Id != null && !string.IsNullOrEmpty(p.Handle))
            .ToList();
    }

    private static int? BrandOf(Product p)
    {
        var m = Regex.Match(p.ProductFamily?.Handle ?? "", @"(?:^|-)brand-(\d+)$");
        return m.Success && int.TryParse(m.Groups[1].Value, out var id) ? id : null;
    }

    private static PlanDto ToDto(Product p, int? brand = null)
        => new(p.Id!.Value, p.Handle, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value, brand ?? BrandOf(p));

    public async Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct)
        => (await Read(async t => new Box<List<Product>>(await OfferedProducts(t)), ct)).Value.Select(p => ToDto(p)).ToList();

    private async Task<Product> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var offered = (await Read(async t => new Box<List<Product>>(await OfferedProducts(t)), ct)).Value;
        return offered.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
               ?? throw new BillingException(404, $"Plan '{handle.Trim()}' is not a plan you can subscribe to.");
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string? userName, string? planHandle, CancellationToken ct)
    {
        var (userId, email) = await ResolveShopper(userName);
        var plan = await OfferedPlan(planHandle, ct);
        var customerId = await EnsureCustomer(userId, email, ct);

        var site = await Read(t => _client.Sites.ReadSite(null, t), ct);
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var key = $"subscribe:{userId}:{plan.Handle}";
        var token = Guid.NewGuid().ToString("N");
        if (!await TryClaim(key, token))
        {
            var existing = await ClaimValue(key);
            throw new BillingException(409, int.TryParse(existing, out var sid)
                ? $"You are already subscribed to plan '{plan.Handle}' (subscription {sid})."
                : $"A subscription to plan '{plan.Handle}' is already being created.");
        }

        try
        {
            var created = await Run<SubscriptionResponse, CreateSubscriptionError>(
                t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = token,
                        },
                    },
                }, NoRetry, t),
                e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null,
                ct, write: true,
                settle: async t =>
                {
                    try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = token }, null, t); }
                    catch (ApiException) { return null; }
                });
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            await SetClaim(key, (sub.Id ?? 0).ToString(CultureInfo.InvariantCulture), "Done");
            return await Describe(sub, ct);
        }
        catch (BillingException ex)
        {
            // an unknown outcome keeps the claim; a refusal releases it
            if (ex.Status != 504) await ReleaseClaim(key);
            throw;
        }
    }

    // ---------------------------------------------------------------- ownership + describe

    private async Task<Subscription> Owned(string? userName, int subscriptionId, CancellationToken ct)
    {
        var (userId, _) = await ResolveShopper(userName);
        return await OwnedBy(userId, subscriptionId, ct);
    }

    private async Task<Subscription> OwnedBy(string userId, int subscriptionId, CancellationToken ct)
    {
        try
        {
            var sub = await Reread(subscriptionId, ct);
            if (sub.Customer?.Reference == userId) return sub;
        }
        catch (BillingException ex) when (ex.Status is 404 or 400) { }
        throw new BillingException(404, "Subscription not found.");
    }

    private async Task<Subscription> Reread(int subscriptionId, CancellationToken ct)
    {
        var r = await Read(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, null, t), ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        var invoices = await ReadAll<Invoice>(async (p, t) => (await _client.Invoices.ListInvoices(new ListInvoicesRequest
        {
            SubscriptionId = sub.Id,
            Status = InvoiceStatus.Open,
            Page = p,
            PerPage = PerPage,
        }, null, t)).Invoices, "The invoice list", ct);
        foreach (var inv in invoices)
        {
            if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
        }
        return true;
    }

    private async Task<SubscriptionDto> Describe(Subscription sub, CancellationToken ct)
    {
        var paid = await Read(async t => new Box<bool>(await IsPaid(sub, t)), ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.Product?.Handle, sub.Product?.Name, sub.State?.Value, paid.Value,
            sub.BalanceInCents ?? 0, sub.CurrentPeriodEndsAt);
    }

    public async Task<SubscriptionDto> GetSubscription(string? userName, int subscriptionId, CancellationToken ct)
        => await Describe(await Owned(userName, subscriptionId, ct), ct);

    // ---------------------------------------------------------------- lifecycle

    private static bool Is(SubscriptionState? s, SubscriptionState v) => s != null && s == v;

    public async Task<SubscriptionDto> Pause(string? userName, int id, CancellationToken ct)
    {
        var sub = await Owned(userName, id, ct);
        if (Is(sub.State, SubscriptionState.OnHold)) throw new BillingException(409, "The subscription is already paused.");
        if (Is(sub.State, SubscriptionState.Canceled)) throw new BillingException(409, "A canceled subscription cannot be paused; restart it first.");
        var r = await Run<SubscriptionResponse, PauseSubscriptionError>(
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, ct, write: true,
            settle: async t => { var s = await Reread(id, t); return Is(s.State, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = s } : null; });
        return await Describe(r.Subscription ?? await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Resume(string? userName, int id, CancellationToken ct)
    {
        var sub = await Owned(userName, id, ct);
        if (!Is(sub.State, SubscriptionState.OnHold)) throw new BillingException(409, "Only a paused subscription can be resumed.");
        var r = await Run<SubscriptionResponse, ResumeSubscriptionError>(
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, ct, write: true,
            settle: async t => { var s = await Reread(id, t); return !Is(s.State, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = s } : null; });
        return await Describe(r.Subscription ?? await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Cancel(string? userName, int id, CancellationToken ct)
    {
        var sub = await Owned(userName, id, ct);
        if (Is(sub.State, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is already canceled.");
        var r = await Run<SubscriptionResponse, CancelSubscriptionError>(
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, NoRetry, t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : null, ct, write: true,
            settle: async t => { var s = await Reread(id, t); return Is(s.State, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = s } : null; });
        return await Describe(r.Subscription ?? await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Restart(string? userName, int id, CancellationToken ct)
    {
        var sub = await Owned(userName, id, ct);
        if (!Is(sub.State, SubscriptionState.Canceled)) throw new BillingException(409, "Only a canceled subscription can be restarted.");
        var r = await Run<SubscriptionResponse, ReactivateSubscriptionError>(
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, ct, write: true,
            settle: async t => { var s = await Reread(id, t); return !Is(s.State, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = s } : null; });
        return await Describe(r.Subscription ?? await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Switch(string? userName, int id, string? planHandle, CancellationToken ct)
    {
        var (userId, _) = await ResolveShopper(userName);
        var sub = await OwnedBy(userId, id, ct);
        var plan = await OfferedPlan(planHandle, ct);
        if (sub.Product?.Handle == plan.Handle) throw new BillingException(409, "The subscription is already on that plan.");

        var oldHandle = sub.Product?.Handle;
        var migrate = Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing);
        Func<CancellationToken, Task<SubscriptionResponse?>> settle = async t =>
        {
            var s = await Reread(id, t);
            return s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null;
        };
        if (migrate)
        {
            await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false },
                    },
                }, NoRetry, t),
                e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, ct, write: true, settle: settle);
        }
        else
        {
            await Run<SubscriptionResponse, UpdateSubscriptionError>(
                t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false },
                    },
                }, NoRetry, t),
                e => e.TryGetErrorListResponse1(out var b) ? ListReason(b) : null, ct, write: true, settle: settle);
        }

        var after = await Reread(id, ct);
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(502, "The billing system accepted the request but the subscription is not on the new plan.");

        // the subscribe claim follows the subscription so the old plan can be subscribed to again
        if (!string.IsNullOrEmpty(oldHandle)) await ReleaseClaim($"subscribe:{userId}:{oldHandle}");
        var newKey = $"subscribe:{userId}:{plan.Handle}";
        if (await TryClaim(newKey, id.ToString(CultureInfo.InvariantCulture)))
            await SetClaim(newKey, id.ToString(CultureInfo.InvariantCulture), "Done");
        return await Describe(after, ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> Usage(string? userName, int id, DateOnly day, CancellationToken ct)
    {
        await Owned(userName, id, ct);
        return await Read(async t =>
        {
            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, null, t);
            var metered = comps.Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();

            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var result = new List<UsageComponentDto>();
            foreach (var c in metered)
            {
                var usages = await ReadAll<UsageResponse>((p, tt) => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PerPage,
                }, null, tt), "The usage list", t);
                decimal qty = 0;
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt == null) continue;
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    qty += QuantityOf(u.Quantity);
                }
                result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, qty));
            }
            return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(x => x.Quantity), result);
        }, ct);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}
