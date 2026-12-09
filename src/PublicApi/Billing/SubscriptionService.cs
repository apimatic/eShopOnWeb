using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Maxio = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A shopper's subscriptions, held in Maxio; the customer's Maxio reference is the JWT user name.</summary>
public class SubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioGateway _maxio;
    private readonly ClaimStore _claims;
    private readonly PlanService _plans;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioGateway maxio, ClaimStore claims, PlanService plans, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _plans = plans;
        _logger = logger;
    }

    // ---- Subscribe ---------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SubscribeAsync(string userName, SubscribeRequest request)
    {
        var plan = await _plans.RequireOfferedByHandleAsync(request.PlanHandle);
        var customerRef = await EnsureCustomerAsync(userName);

        // No card details: Maxio is told to collect by invoice, never to charge a card on file.
        var site = await _maxio.Call((c, ct) => c.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var attempt = Guid.NewGuid().ToString("N");
        var response = await _maxio.Write(
            (c, ct) => c.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new Maxio.CreateSubscriptionRequest
                {
                    Subscription = new Maxio.CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerReference = customerRef,
                        PaymentCollectionMethod = method,
                        Reference = attempt
                    }
                }
            }, cancellationToken: ct),
            async (c, ct) =>
            {
                try { return await c.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = attempt }, cancellationToken: ct); }
                catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
            });
        var sub = response.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription.");
        return await ToDtoAsync(sub);
    }

    private async Task<string> EnsureCustomerAsync(string userName)
    {
        async Task<Maxio.Customer?> FindAsync(MaxioAdvancedBilling.MaxioAdvancedBillingClient c, CancellationToken ct)
        {
            try { return (await c.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct)).Customer; }
            catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var existing = await _maxio.Call(FindAsync);
            if (existing != null)
                return existing.Reference ?? userName;

            if (!userName.Contains('@') || userName.StartsWith('@') || userName.EndsWith('@'))
                throw BillingException.BadRequest("Your user name is not an email address, so a billing account cannot be created for it.");

            var claimKey = $"customer:{userName.ToLowerInvariant()}";
            if (await _claims.TryClaimAsync(claimKey, _maxio.Token))
            {
                try
                {
                    var created = await _maxio.Write(
                        (c, ct) => c.Customers.CreateCustomer(new CreateCustomerOperationRequest
                        {
                            Body = new Maxio.CreateCustomerRequest
                            {
                                Customer = new Maxio.CreateCustomer
                                {
                                    FirstName = userName[..userName.IndexOf('@')],
                                    LastName = "Shopper",
                                    Email = userName,
                                    Reference = userName
                                }
                            }
                        }, cancellationToken: ct),
                        async (c, ct) =>
                        {
                            var f = await FindAsync(c, ct);
                            return f == null ? null : new Maxio.CustomerResponse { Customer = f };
                        });
                    await _claims.CompleteAsync(claimKey, (created.Customer.Id ?? 0).ToString(CultureInfo.InvariantCulture), CancellationToken.None);
                    return created.Customer.Reference ?? userName;
                }
                catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500)
                {
                    await _claims.ReleaseAsync(claimKey, CancellationToken.None);
                    throw;
                }
            }
            await Task.Delay(500, _maxio.Token); // another request is creating this shopper's account
        }
        throw BillingException.Conflict("Your billing account is being created by another request; try again.");
    }

    // ---- Read ----------------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> GetAsync(string userName, int subscriptionId)
    {
        var sub = await RequireOwnedAsync(userName, subscriptionId);
        return await ToDtoAsync(sub);
    }

    /// <summary>The subscription, if it exists and belongs to the caller; otherwise the same 404 either way.</summary>
    private async Task<Maxio.Subscription> RequireOwnedAsync(string userName, int subscriptionId)
    {
        var sub = await ReadAsync(subscriptionId);
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.OrdinalIgnoreCase))
            throw BillingException.NotFound($"There is no subscription {subscriptionId}.");
        return sub;
    }

    private async Task<Maxio.Subscription> ReadAsync(int subscriptionId)
    {
        try
        {
            var response = await _maxio.Call((c, ct) => c.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
            return response.Subscription ?? throw BillingException.NotFound($"There is no subscription {subscriptionId}.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw BillingException.NotFound($"There is no subscription {subscriptionId}.");
        }
    }

    private async Task<SubscriptionDto> ToDtoAsync(Maxio.Subscription sub)
    {
        var balance = (sub.BalanceInCents ?? 0) / 100m;
        var owes = (sub.BalanceInCents ?? 0) > 0 || await HasOpenInvoiceAsync(sub.Id ?? 0);
        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.Value ?? string.Empty,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            Paid = !owes,
            Balance = balance,
            NextBillingAt = sub.CurrentPeriodEndsAt,
            CanceledAt = sub.CanceledAt
        };
    }

    /// <summary>An invoice with money still due on this subscription (the balance field alone can miss open invoices).</summary>
    private async Task<bool> HasOpenInvoiceAsync(int subscriptionId)
    {
        for (var page = 1; page <= 5; page++)
        {
            var current = page;
            var response = await _maxio.Call((c, ct) => c.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId,
                Page = current,
                PerPage = PageSize
            }, cancellationToken: ct));
            foreach (var invoice in response.Invoices)
            {
                var status = invoice.Status?.Value;
                if (status is "paid" or "voided" or "canceled" or "draft")
                    continue;
                if (decimal.TryParse(invoice.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return true;
            }
            if (response.Invoices.Count < PageSize)
                return false;
        }
        _logger.LogWarning("Invoice list for subscription {SubscriptionId} hit the page ceiling", subscriptionId);
        return false;
    }

    // ---- State changes -------------------------------------------------------------------------------------

    public Task<SubscriptionDto> PauseAsync(string userName, int id) => ChangeStateAsync(userName, id,
        sub => IsAny(sub, "active", "trialing", "assessing", "past_due", "soft_failure")
            ? null : $"Only an active subscription can be paused; this one is {StateOf(sub)}.",
        (c, ct) => c.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
        sub => IsAny(sub, "on_hold"));

    public Task<SubscriptionDto> ResumeAsync(string userName, int id) => ChangeStateAsync(userName, id,
        sub => IsAny(sub, "on_hold") ? null : $"Only a paused subscription can be resumed; this one is {StateOf(sub)}.",
        (c, ct) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
        sub => !IsAny(sub, "on_hold"));

    public Task<SubscriptionDto> CancelAsync(string userName, int id) => ChangeStateAsync(userName, id,
        sub => IsAny(sub, "canceled", "expired") ? $"The subscription is already {StateOf(sub)}." : null,
        (c, ct) => c.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
        sub => IsAny(sub, "canceled"));

    public Task<SubscriptionDto> RestartAsync(string userName, int id) => ChangeStateAsync(userName, id,
        sub => IsAny(sub, "canceled", "unpaid", "trial_ended") ? null : $"Only a cancelled subscription can be restarted; this one is {StateOf(sub)}.",
        (c, ct) => c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
        sub => IsAny(sub, "active", "trialing"));

    private async Task<SubscriptionDto> ChangeStateAsync(
        string userName, int id,
        Func<Maxio.Subscription, string?> refuse,
        Func<MaxioAdvancedBilling.MaxioAdvancedBillingClient, CancellationToken, Task<Maxio.SubscriptionResponse>> call,
        Func<Maxio.Subscription, bool> done)
    {
        var sub = await RequireOwnedAsync(userName, id);
        var reason = refuse(sub);
        if (reason != null)
            throw BillingException.Conflict(reason);

        return await WithLockAsync(id, async () =>
        {
            var response = await Step(call, done, id);
            return await ToDtoAsync(response.Subscription ?? await ReadAsync(id));
        });
    }

    private Task<Maxio.SubscriptionResponse> Step(
        Func<MaxioAdvancedBilling.MaxioAdvancedBillingClient, CancellationToken, Task<Maxio.SubscriptionResponse>> call,
        Func<Maxio.Subscription, bool> done, int id) =>
        _maxio.Write(call, async (c, ct) =>
        {
            var current = await c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return current.Subscription != null && done(current.Subscription) ? current : null;
        });

    // ---- Switch plan -----------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, SwitchPlanRequest request)
    {
        var plan = await _plans.RequireOfferedByHandleAsync(request.PlanHandle);
        var handle = plan.Handle!;
        var sub = await RequireOwnedAsync(userName, id);
        var onPlan = string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase);

        bool OnNewPlanAndLive(Maxio.Subscription s) =>
            string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) && IsAny(s, "active", "trialing");

        if (onPlan && IsAny(sub, "active", "trialing"))
            throw BillingException.Conflict("The subscription is already on that plan.");
        if (onPlan && IsAny(sub, "canceled", "unpaid", "trial_ended"))
            throw BillingException.Conflict("The subscription is already on that plan; restart it instead.");

        Task<Maxio.SubscriptionResponse> Migrate(MaxioAdvancedBilling.MaxioAdvancedBillingClient c, CancellationToken ct) =>
            c.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new Maxio.SubscriptionProductMigrationRequest
                {
                    Migration = new Maxio.SubscriptionProductMigration { ProductHandle = handle }
                }
            }, cancellationToken: ct);

        Task<Maxio.SubscriptionResponse> Reactivate(MaxioAdvancedBilling.MaxioAdvancedBillingClient c, CancellationToken ct) =>
            c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct);

        return await WithLockAsync(id, async () =>
        {
            Maxio.SubscriptionResponse result;
            if (IsAny(sub, "active", "trialing"))
            {
                result = await Step(Migrate, OnNewPlanAndLive, id);
            }
            else if (IsAny(sub, "on_hold"))
            {
                await Step((c, ct) => c.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                    s => !IsAny(s, "on_hold"), id);
                result = await Step(Migrate, OnNewPlanAndLive, id);
            }
            else if (IsAny(sub, "canceled", "unpaid", "trial_ended"))
            {
                // A cancelled subscription is put on the new plan and brought back, so it ends active on it.
                try
                {
                    await Step((c, ct) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new Maxio.UpdateSubscriptionRequest { Subscription = new Maxio.UpdateSubscription { ProductHandle = handle } }
                    }, cancellationToken: ct),
                        s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase), id);
                    result = await Step(Reactivate, OnNewPlanAndLive, id);
                }
                catch (BillingException ex) when (ex.StatusCode == 409)
                {
                    // Maxio will not change the product of a cancelled subscription: bring it back, then migrate.
                    _logger.LogInformation("Product change on cancelled subscription {Id} refused; reactivating then migrating", id);
                    await Step(Reactivate, s => IsAny(s, "active", "trialing"), id);
                    result = await Step(Migrate, OnNewPlanAndLive, id);
                }
            }
            else
            {
                throw BillingException.Conflict($"A subscription that is {StateOf(sub)} cannot be switched to another plan.");
            }
            return await ToDtoAsync(result.Subscription ?? await ReadAsync(id));
        });
    }

    // ---- Usage for a day -------------------------------------------------------------------------------------

    public async Task<DailyUsageResponse> GetUsageAsync(string userName, int id, string? dateText)
    {
        if (string.IsNullOrWhiteSpace(dateText)
            || !DateOnly.TryParseExact(dateText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required in the form YYYY-MM-DD.");

        await RequireOwnedAsync(userName, id);

        var components = await _maxio.Call((c, ct) => c.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = components.Select(r => r.Component)
            .Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null)
            .ToList();

        // Maxio filters on whole dates; ask for a wider window and keep only the requested local day.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var response = new DailyUsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var component in metered)
        {
            var componentId = component!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            var complete = false;
            for (var page = 1; page <= MaxPages && !complete; page++)
            {
                var current = page;
                var batch = await _maxio.Call((c, ct) => c.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = current,
                    PerPage = PageSize
                }, cancellationToken: ct));
                foreach (var item in batch)
                {
                    var usage = item.Usage;
                    if (usage.CreatedAt == null || DateOnly.FromDateTime(usage.CreatedAt.Value.DateTime) != day)
                        continue;
                    entries.Add(new UsageEntryDto
                    {
                        Id = usage.Id,
                        Quantity = ReadQuantity(usage),
                        Memo = usage.Memo,
                        RecordedAt = usage.CreatedAt
                    });
                }
                complete = batch.Count < PageSize;
                if (!complete && page == MaxPages)
                    response.Truncated = true;
            }
            response.Components.Add(new ComponentUsageDto
            {
                ComponentId = componentId,
                Name = component.Name,
                Unit = component.UnitName,
                TotalQuantity = entries.Sum(e => e.Quantity),
                Entries = entries
            });
        }
        return response;
    }

    private static decimal ReadQuantity(Maxio.Usage usage)
    {
        var q = usage.Quantity;
        if (q != null)
        {
            if (q.TryGetInt(out var i)) return i;
            if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        }
        throw new BillingException(502, "The billing system returned a usage quantity that could not be read.");
    }

    // ---- Staff: next billing date ----------------------------------------------------------------------------

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, SetNextBillingDateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Date)
            || !DateOnly.TryParseExact(request.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required in the form YYYY-MM-DD.");

        var sub = await ReadAsync(id);
        if (!IsAny(sub, "active", "trialing"))
            throw BillingException.Conflict($"The next billing date of a subscription that is {StateOf(sub)} cannot be set.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw BillingException.BadRequest("date must be in the future.");

        // Noon in the site's own offset (the one Maxio reports the subscription's dates in): the date cannot slip a day.
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        return await WithLockAsync(id, async () =>
        {
            var response = await Step((c, ct) => c.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new Maxio.UpdateSubscriptionRequest { Subscription = new Maxio.UpdateSubscription { NextBillingAt = target } }
            }, cancellationToken: ct),
                s => s.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == day, id);

            // The update response does not echo next_billing_at: confirm by reading the subscription back.
            var updated = await ReadAsync(id);
            if (updated.CurrentPeriodEndsAt == null || DateOnly.FromDateTime(updated.CurrentPeriodEndsAt.Value.DateTime) != day)
                throw new BillingException(502, "The billing system accepted the change but did not move the next billing date.");
            return await ToDtoAsync(updated);
        });
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>One state-changing operation at a time per subscription; the claim is released when it ends.</summary>
    private async Task<T> WithLockAsync<T>(int id, Func<Task<T>> body)
    {
        var key = $"subop:{id}";
        if (!await _claims.TryClaimAsync(key, _maxio.Token))
            throw BillingException.Conflict("Another change to this subscription is in progress; try again shortly.");
        try
        {
            return await body();
        }
        finally
        {
            await _claims.ReleaseAsync(key, CancellationToken.None);
        }
    }

    private static string StateOf(Maxio.Subscription sub) => sub.State?.Value ?? "in an unknown state";

    private static bool IsAny(Maxio.Subscription sub, params string[] states) =>
        sub.State != null && states.Contains(sub.State.Value);
}
