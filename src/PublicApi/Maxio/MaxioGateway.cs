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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The only class that talks to Maxio. Every SDK call goes through <c>Call</c>, which bounds the
/// whole request, settles unknown outcomes and translates SDK failures into <see cref="MaxioException"/>.
/// This part holds the shopper-facing operations; staff operations are in MaxioGateway.Admin.cs.
/// </summary>
public partial class MaxioGateway
{
    public const string BrandFamilyPrefix = "eshop-brand-";
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 25;
    private const int MaxMeteredComponents = 20;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    /// <summary>
    /// The plans the shop offers: live Maxio products in the family of a brand that is still in the catalog.
    /// <c>Truncated</c> is true when the page ceiling stopped the read.
    /// </summary>
    public async Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var valid = (await _db.CatalogBrands.AsNoTracking().Select(b => b.Id).ToListAsync(ct)).ToHashSet();
        var plans = new List<PlanDto>();
        var truncated = false;

        using var budget = Budget(ct);
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var products = await Call(t => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PlanPageSize }, cancellationToken: t), budget.Token);
            foreach (var item in products)
            {
                var p = item.Product;
                if (p?.Id is null || p.Handle is null || p.ArchivedAt is not null) continue;
                var familyHandle = p.ProductFamily?.Handle;
                if (familyHandle is null || !familyHandle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)) continue;
                if (!int.TryParse(familyHandle.AsSpan(BrandFamilyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)
                    || !valid.Contains(brandId)) continue;
                plans.Add(new PlanDto
                {
                    Id = p.Id.Value,
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
                    BrandId = brandId
                });
            }
            if (products.Count < PlanPageSize) break;
        }
        return (plans, truncated);
    }

    /// <summary>Resolves a plan the shop offers; refuses (never guesses) when the catalog cannot be fully read.</summary>
    private async Task<PlanDto> ResolveOfferedPlanAsync(Func<PlanDto, bool> match, string what, CancellationToken ct)
    {
        var (plans, truncated) = await ListPlansAsync(ct);
        var plan = plans.FirstOrDefault(match);
        if (plan is not null) return plan;
        if (truncated) throw new MaxioException(503, "The plan catalog is too large to verify; try again later.");
        throw new MaxioException(404, $"Unknown plan {what}.");
    }

    // -------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        var plan = await ResolveOfferedPlanAsync(p => p.Handle == planHandle, $"'{planHandle}'", ct);
        var customerId = await EnsureCustomerAsync(shopper, ct);

        using var budget = Budget(ct);
        var site = await Call(t => _client.Sites.ReadSite(cancellationToken: t), budget.Token);
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var existing = await Call(t => _client.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), budget.Token);
        if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle && IsLive(s.Subscription.State)))
            throw new MaxioException(409, "You already have a live subscription to this plan.");

        // claim -> SDK call -> record the result
        var claimKey = $"subscribe:{shopper}:{plan.Handle}";
        if (!await TryClaimAsync(claimKey, ct))
            throw new MaxioException(409, "A subscribe for this plan is already in progress.");

        var reference = Guid.NewGuid().ToString("N");
        var unknown = false;
        try
        {
            var response = await Call(t => _client.Subscriptions.CreateSubscription(
                new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }, cancellationToken: t), budget.Token,
                reconcile: t => FindByReferenceAsync(reference, t));
            return ToDto(response.Subscription);
        }
        catch (MaxioException e) when (e.OutcomeUnknown) { unknown = true; throw; }
        finally
        {
            if (!unknown) await ReleaseClaimAsync(claimKey);
        }
    }

    private async Task<SubscriptionResponse?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(
                new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (ApiException<FindSubscriptionError> e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string shopper, int subscriptionId, CancellationToken ct)
    {
        using var budget = Budget(ct);
        return ToDto(await LoadOwnedAsync(shopper, subscriptionId, budget.Token));
    }

    public Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct) =>
        ChangeStatusAsync(shopper, id, ct,
            s => s == SubscriptionState.Active || s == SubscriptionState.Trialing ? null : "Only an active or trialing subscription can be paused.",
            t => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => s == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct) =>
        ChangeStatusAsync(shopper, id, ct,
            s => s == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
            t => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => s != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct) =>
        ChangeStatusAsync(shopper, id, ct,
            s => s == SubscriptionState.Canceled || s == SubscriptionState.Expired ? "The subscription is already cancelled." : null,
            t => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => s == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct) =>
        ChangeStatusAsync(shopper, id, ct,
            s => s == SubscriptionState.Canceled ? null : "Only a cancelled subscription can be restarted.",
            t => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t),
            s => s != SubscriptionState.Canceled);

    private async Task<SubscriptionDto> ChangeStatusAsync(string shopper, int id, CancellationToken ct,
        Func<SubscriptionState?, string?> guard,
        Func<CancellationToken, Task<SubscriptionResponse>> operation,
        Func<SubscriptionState?, bool> settled)
    {
        using var budget = Budget(ct);
        var current = await LoadOwnedAsync(shopper, id, budget.Token);
        var refusal = guard(current.State);
        if (refusal is not null) throw new MaxioException(409, refusal);

        var response = await Call(operation, budget.Token, reconcile: async t =>
        {
            var reread = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
            return settled(reread.Subscription?.State) ? new SubscriptionResponse { Subscription = reread.Subscription! } : null;
        });
        return ToDto(response.Subscription);
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(string shopper, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        var plan = await ResolveOfferedPlanAsync(p => p.Handle == planHandle, $"'{planHandle}'", ct);

        using var budget = Budget(ct);
        var current = await LoadOwnedAsync(shopper, id, budget.Token);
        if (current.Product?.Handle == plan.Handle)
            throw new MaxioException(409, "The subscription is already on this plan.");

        // Any state is allowed, including a cancelled subscription: this changes the plan, not the state.
        var response = await Call(t => _client.Subscriptions.UpdateSubscription(
            new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: t), budget.Token, reconcile: async t =>
        {
            var reread = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
            return reread.Subscription?.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = reread.Subscription } : null;
        });

        if (response.Subscription?.Product?.Handle != plan.Handle)
            throw new MaxioException(422, "Maxio did not switch the subscription to the requested plan.");
        return ToDto(response.Subscription);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> GetUsageAsync(string shopper, int id, DateOnly date, CancellationToken ct)
    {
        using var budget = Budget(ct);
        await LoadOwnedAsync(shopper, id, budget.Token);

        var components = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), budget.Token);
        var metered = components
            .Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        var result = new UsageDto { SubscriptionId = id, Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        if (metered.Count > MaxMeteredComponents) { result.Truncated = true; metered = metered.Take(MaxMeteredComponents).ToList(); }

        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        foreach (var component in metered)
        {
            var componentId = (int)component!.ComponentId!.Value;
            var dto = new ComponentUsageDto
            {
                ComponentId = componentId,
                ComponentHandle = component.ComponentHandle,
                Name = component.Name,
                UnitName = component.UnitName
            };
            var allNumeric = true;
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { dto.Truncated = true; result.Truncated = true; break; }
                var usages = await Call(t => _client.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200
                    }, cancellationToken: t), budget.Token);
                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage is null) continue;
                    // The window runs midnight D to midnight D+1: keep what falls on D in the site's own offset.
                    if (usage.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != date) continue;
                    var q = QuantityText(usage.Quantity);
                    if (decimal.TryParse(q, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) total += n; else allNumeric = false;
                    dto.Usages.Add(new UsageEntryDto { Quantity = q, Memo = usage.Memo, CreatedAt = usage.CreatedAt });
                }
                if (usages.Count < 200) break;
            }
            dto.Total = allNumeric ? total : null;
            result.Components.Add(dto);
        }
        return result;
    }

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var l)) return l.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    // -------------------------------------------------------------- helpers

    internal async Task<Subscription> LoadOwnedAsync(string shopper, int id, CancellationToken budgetToken)
    {
        var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperName == shopper, budgetToken);
        if (link?.MaxioCustomerId is null) throw new MaxioException(404, "Subscription not found.");

        var sub = (await Call(t => _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), budgetToken)).Subscription;
        // Not-owned answers like not-found, so other shoppers' ids are not revealed.
        if (sub?.Customer?.Id != link.MaxioCustomerId) throw new MaxioException(404, "Subscription not found.");
        return sub;
    }

    private async Task<int> EnsureCustomerAsync(string shopper, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.ShopperName == shopper, ct);
        if (link?.MaxioCustomerId is { } known) return known;

        using var budget = Budget(ct);
        if (link is null)
        {
            link = new MaxioCustomerLink { ShopperName = shopper };
            _db.MaxioCustomerLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);   // the claim: primary key ShopperName
            }
            catch (DbUpdateException)
            {
                _db.Entry(link).State = EntityState.Detached;
                var other = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperName == shopper, ct);
                if (other?.MaxioCustomerId is { } done) return done;
                var found = await CustomerByReferenceAsync(shopper, budget.Token);
                if (found is not null) return found.Value;
                throw new MaxioException(409, "Your billing account is being set up; try again shortly.");
            }
        }

        int customerId;
        var existing = await CustomerByReferenceAsync(shopper, budget.Token);
        if (existing is not null)
        {
            customerId = existing.Value;
        }
        else
        {
            var user = await _users.FindByNameAsync(shopper);
            var email = user?.Email ?? (shopper.Contains('@') ? shopper : null);
            if (string.IsNullOrWhiteSpace(email))
            {
                _db.MaxioCustomerLinks.Remove(link);
                await _db.SaveChangesAsync(ct);
                throw new MaxioException(422, "Your account has no email address on file.");
            }
            var created = await Call(t => _client.Customers.CreateCustomer(
                new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = email.Split('@')[0], LastName = "Shopper", Email = email, Reference = shopper }
                    }
                }, cancellationToken: t), budget.Token, reconcile: async t =>
                {
                    try { return await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: t); }
                    catch (ApiException<RawError> e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
                });
            customerId = created.Customer?.Id ?? throw new MaxioException(502, "Maxio returned a customer without an id.");
        }

        link.MaxioCustomerId = customerId;
        await _db.SaveChangesAsync(ct);
        return customerId;
    }

    private async Task<int?> CustomerByReferenceAsync(string reference, CancellationToken budgetToken)
    {
        try
        {
            var r = await Call(t => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), budgetToken);
            return r.Customer?.Id;
        }
        catch (MaxioException e) when (e.StatusCode == 404) { return null; }
    }

    private static bool IsLive(SubscriptionState? s) => !(s == SubscriptionState.Canceled || s == SubscriptionState.Expired);

    private static SubscriptionDto ToDto(Subscription? s)
    {
        if (s?.Id is null) throw new MaxioException(502, "Maxio returned a subscription without an id.");
        if (s.BalanceInCents is null) throw new MaxioException(502, "The subscription balance is unavailable.");
        var balance = s.BalanceInCents.Value / 100m;
        return new SubscriptionDto
        {
            Id = (int)s.Id.Value,
            State = s.State?.Value ?? "unknown",
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = balance <= 0,
            BalanceDue = balance > 0 ? balance : 0,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt
        };
    }
}
