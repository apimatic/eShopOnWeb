using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Shopper-facing subscription features. The caller is the JWT name; Maxio's customer reference is that same name.</summary>
public class ShopperBilling
{
    private const int UsagePerPage = 200;
    private const int UsageMaxPages = 25;
    private const int InvoicePerPage = 200;
    private const int InvoiceMaxPages = 5;

    private readonly MaxioGateway _gw;
    private readonly PlanCatalog _plans;
    private readonly BillingClaims _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<ShopperBilling> _logger;

    public ShopperBilling(MaxioGateway gw, PlanCatalog plans, BillingClaims claims, UserManager<ApplicationUser> users, ILogger<ShopperBilling> logger)
    {
        _gw = gw;
        _plans = plans;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- F1

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken requestAborted)
    {
        var ct = _gw.Begin(requestAborted);
        var offered = await _plans.OfferedAsync(ct);
        return new ListPlansResponse(offered.Products.Select(ToPlanDto).ToList(), offered.Truncated);
    }

    public static PlanDto ToPlanDto(Product p) => new(
        p.Id ?? 0, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name, p.Interval, p.IntervalUnit?.Value);

    // ---------------------------------------------------------------- F2

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken requestAborted)
    {
        var ct = _gw.Begin(requestAborted);
        var plan = await _plans.RequireOfferedAsync(planHandle, ct);   // invariant: handle is one the plans list offers

        var claimKey = $"subscribe:{user}:{plan.Handle}";
        var reference = await _claims.ClaimAsync(claimKey, "subscribe", ct);
        var keepClaim = false;
        try
        {
            var customerId = await EnsureCustomerAsync(user, ct);
            var site = await _plans.SiteAsync(ct);
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var refText = reference.ToString("N");

            var created = await _gw.Write(
                () => _gw.Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = refText,
                        },
                    },
                }, cancellationToken: ct),
                async settleCt =>
                {
                    try
                    {
                        var found = await _gw.Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = refText }, cancellationToken: settleCt);
                        return Settled<SubscriptionResponse>.Applied(found);
                    }
                    catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex) when (MaxioGateway.IsStatus(ex, 404))
                    {
                        return Settled<SubscriptionResponse>.NotApplied();
                    }
                },
                "the subscription");
            return await ToDtoAsync(created.Subscription, ct);
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    /// <summary>Find-or-create the Maxio customer whose reference is the JWT name.</summary>
    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(user, ct);
        if (existing != null) return existing.Id!.Value;

        var identity = await _users.FindByNameAsync(user)
            ?? throw new BillingException(404, "The signed-in user does not exist.");
        var email = identity.Email ?? identity.UserName ?? user;
        var local = email.Split('@')[0];

        var claimKey = $"customer:{user}";
        await _claims.ClaimAsync(claimKey, "create-customer", ct);
        var keepClaim = false;
        try
        {
            var request = new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local, LastName = "Shopper", Email = email, Reference = user },
                },
            };
            CustomerResponse created;
            try
            {
                created = await _gw.Write(
                    () => _gw.Client.Customers.CreateCustomer(request, cancellationToken: ct),
                    async settleCt =>
                    {
                        var found = await FindCustomerRawAsync(user, settleCt);
                        return found == null ? Settled<CustomerResponse>.NotApplied() : Settled<CustomerResponse>.Applied(found);
                    },
                    "the customer record");
            }
            catch (BillingException b) when (b.InnerException is MaxioAdvancedBilling.Core.Exceptions.ApiException { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity })
            {
                // Remedy: the reference already exists (another request made it) -> use that customer.
                var found = await FindCustomerAsync(user, ct);
                if (found == null) throw;
                _logger.LogWarning("Customer for {User} already existed; using it", user);
                return found.Id!.Value;
            }
            return created.Customer.Id!.Value;
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var r = await _gw.Read(() => FindCustomerRawAsync(reference, ct));
        return r?.Customer;
    }

    private async Task<CustomerResponse?> FindCustomerRawAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _gw.Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.SdkException ex) when (MaxioGateway.IsStatus(ex, 404))
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- F3

    public async Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken requestAborted)
    {
        var ct = _gw.Begin(requestAborted);
        var sub = await OwnedAsync(user, id, ct);
        return await ToDtoAsync(sub, ct);
    }

    /// <summary>Reads the subscription and proves the caller owns it. Someone else's id answers like an unknown one.</summary>
    private async Task<Subscription> OwnedAsync(string user, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = (await _gw.Read(() => ReadAsync(id, ct))).Subscription;
        }
        catch (BillingException b) when (b.StatusCode == 404)
        {
            throw new BillingException(404, "No such subscription.");
        }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "No such subscription.");
        return sub;
    }

    private Task<SubscriptionResponse> ReadAsync(int id, CancellationToken ct) =>
        _gw.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? 0;
        var paid = await IsPaidAsync(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, balance, paid, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    /// <summary>
    /// paid = nothing owed: balance not positive and, where the balance may not include open invoices
    /// (Relationship Invoicing sites, or an unknown balance), no open invoice with an amount due.
    /// </summary>
    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents > 0) return false;
        var site = await _plans.SiteAsync(ct);
        if (s.BalanceInCents != null && site.RelationshipInvoicingEnabled != true) return true;

        for (var page = 1; page <= InvoiceMaxPages; page++)
        {
            var batch = await _gw.Read(() => _gw.Client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = InvoicePerPage,
            }, cancellationToken: ct));
            var invoices = batch.Invoices ?? new List<Invoice>();
            foreach (var inv in invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (invoices.Count < InvoicePerPage) return true;
        }
        throw new BillingException(502, "The subscription's balance could not be read in full; try again.");
    }

    // ---------------------------------------------------------------- F4 / F5

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        MutateAsync(user, id, ct, "pause",
            refuse: s => s.State == SubscriptionState.Canceled ? "A cancelled subscription cannot be paused; restart it first."
                : s.State == SubscriptionState.OnHold ? "The subscription is already paused."
                : s.State == SubscriptionState.Expired ? "An expired subscription cannot be paused." : null,
            call: (sid, c) => _gw.Client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = sid }, cancellationToken: c),
            landed: s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        MutateAsync(user, id, ct, "resume",
            refuse: s => s.State != SubscriptionState.OnHold ? "Only a paused subscription can be resumed." : null,
            call: (sid, c) => _gw.Client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = sid }, cancellationToken: c),
            landed: s => s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Canceled);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        MutateAsync(user, id, ct, "cancel",
            refuse: s => s.State == SubscriptionState.Canceled ? "The subscription is already cancelled." : null,
            call: (sid, c) => _gw.Client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = sid }, cancellationToken: c),
            landed: s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        MutateAsync(user, id, ct, "restart",
            refuse: s => s.State != SubscriptionState.Canceled ? "Only a cancelled subscription can be restarted." : null,
            call: (sid, c) => _gw.Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = sid,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },   // restarting must not forgive what is owed
            }, cancellationToken: c),
            landed: s => s.State != SubscriptionState.Canceled);

    /// <summary>
    /// Shared shape of pause / resume / cancel / restart: own -> pre-check state (409 with reason) -> claim -> write
    /// (unknown outcome settled by re-read) -> on a Maxio 422, re-read: if the change already landed, answer with it.
    /// </summary>
    private async Task<SubscriptionDto> MutateAsync(
        string user, int id, CancellationToken requestAborted, string what,
        Func<Subscription, string?> refuse,
        Func<int, CancellationToken, Task<SubscriptionResponse>> call,
        Func<Subscription, bool> landed)
    {
        var ct = _gw.Begin(requestAborted);
        var sub = await OwnedAsync(user, id, ct);
        if (refuse(sub) is { } reason) throw new BillingException(409, reason);

        var claimKey = $"sub:{id}";
        await _claims.ClaimAsync(claimKey, what, ct);
        var keepClaim = false;
        try
        {
            try
            {
                var response = await _gw.Write(
                    () => call(id, ct),
                    async settleCt =>
                    {
                        var now = (await ReadAsync(id, settleCt)).Subscription;
                        return landed(now) ? Settled<SubscriptionResponse>.Applied(new SubscriptionResponse { Subscription = now }) : Settled<SubscriptionResponse>.NotApplied();
                    },
                    $"the {what}");
                return await ToDtoAsync(response.Subscription, ct);
            }
            catch (BillingException b) when (b.InnerException is MaxioAdvancedBilling.Core.Exceptions.ApiException { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity })
            {
                // Remedy: Maxio says it cannot do it -- re-read; when the change is already in place, that is the answer.
                var now = (await _gw.Read(() => ReadAsync(id, ct))).Subscription;
                if (!landed(now)) throw;
                _logger.LogWarning("{What} on subscription {Id} had already landed", what, id);
                return await ToDtoAsync(now, ct);
            }
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    // ---------------------------------------------------------------- F6

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken requestAborted)
    {
        var ct = _gw.Begin(requestAborted);
        var plan = await _plans.RequireOfferedAsync(planHandle, ct);   // invariant: handle is one the plans list offers
        var sub = await OwnedAsync(user, id, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        var claimKey = $"sub:{id}";
        await _claims.ClaimAsync(claimKey, "switch", ct);
        var keepClaim = false;
        try
        {
            Task<SubscriptionResponse> Migrate() => _gw.Client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },   // keep the billing date
                },
            }, cancellationToken: ct);

            Task<SubscriptionResponse> ChangeProduct() => _gw.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, cancellationToken: ct);

            async Task<Settled<SubscriptionResponse>> Settle(CancellationToken settleCt)
            {
                var now = (await ReadAsync(id, settleCt)).Subscription;
                return string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal)
                    ? Settled<SubscriptionResponse>.Applied(new SubscriptionResponse { Subscription = now })
                    : Settled<SubscriptionResponse>.NotApplied();
            }

            // A cancelled subscription takes the product change directly (it stays cancelled, on the new plan);
            // anything else is migrated, and if Maxio refuses the migration the plain product change is the remedy.
            var cancelled = sub.State == SubscriptionState.Canceled;
            try
            {
                var response = await _gw.Write(cancelled ? ChangeProduct : Migrate, Settle, "the plan switch");
                return await ToDtoAsync(response.Subscription, ct);
            }
            catch (BillingException b) when (!cancelled && b.InnerException is MaxioAdvancedBilling.Core.Exceptions.ApiException { StatusCode: System.Net.HttpStatusCode.UnprocessableEntity })
            {
                _logger.LogWarning("Migration of subscription {Id} refused; changing product instead", id);
                var response = await _gw.Write(ChangeProduct, Settle, "the plan switch");
                return await ToDtoAsync(response.Subscription, ct);
            }
        }
        catch (BillingException b) when (b.OutcomeUnknown)
        {
            keepClaim = true;
            await _claims.MarkUnknownAsync(claimKey);
            throw;
        }
        finally
        {
            if (!keepClaim) await _claims.ReleaseAsync(claimKey);
        }
    }

    // ---------------------------------------------------------------- F7

    public async Task<SubscriptionUsageResponse> UsageAsync(string user, int id, string? date, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "Query parameter 'date' is required and must be a real date in YYYY-MM-DD form.");

        var ct = _gw.Begin(requestAborted);
        await OwnedAsync(user, id, ct);

        var components = await _gw.Read(() => _gw.Client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = components.Select(c => c.Component)
            .Where(c => c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null && c.ComponentId != null)
            .ToList();

        // Maxio's since/until bounds are inclusive of midnight, so widen by a day and keep only the requested local date.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var truncated = false;
        var result = new List<ComponentUsageDto>();
        foreach (var component in metered)
        {
            var records = new List<UsageRecordDto>();
            decimal total = 0;
            var numeric = true;
            var done = false;
            for (var page = 1; page <= UsageMaxPages && !done; page++)
            {
                var batch = await _gw.Read(() => _gw.Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = component.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = UsagePerPage,
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is not { } created || DateOnly.FromDateTime(created.DateTime) != day) continue;
                    var qty = QuantityText(u.Quantity);
                    if (decimal.TryParse(qty, NumberStyles.Number, CultureInfo.InvariantCulture, out var q)) total += q; else numeric = false;
                    records.Add(new UsageRecordDto(u.Id, qty, u.Memo, created));
                }
                if (batch.Count < UsagePerPage) done = true;
                else if (page == UsageMaxPages) truncated = true;
            }
            result.Add(new ComponentUsageDto(component.ComponentId, component.Name, component.UnitName, records, numeric ? total : null));
        }
        return new SubscriptionUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        if (q.TryGetString(out var s)) return s;
        return null;
    }
}
