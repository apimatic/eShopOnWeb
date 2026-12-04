using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    private const int InvoicePageSize = 200;
    private const int InvoicePageCap = 25;

    private static string StateOf(Subscription s) => s.State?.Value ?? string.Empty;
    private static bool IsLive(string state) => state is "active" or "trialing";
    private static long Ticks(Subscription s) => s.UpdatedAt?.UtcTicks ?? 0;

    // ------------------------------------------------------------ reads and ownership

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>The subscription, provided it belongs to <paramref name="username"/>. Anyone else's looks like it does not exist.</summary>
    private async Task<Subscription> OwnedAsync(int id, string username, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (MaxioNotFoundException) { throw new MaxioNotFoundException("Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, CustomerReference(username), StringComparison.Ordinal))
            throw new MaxioNotFoundException("Subscription not found.");
        return sub;
    }

    /// <summary>For staff: any subscription this app created.</summary>
    private async Task<Subscription> AppSubscriptionAsync(int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (MaxioNotFoundException) { throw new MaxioNotFoundException("Subscription not found."); }
        if (sub.Customer?.Reference?.StartsWith(CustomerReferencePrefix, StringComparison.Ordinal) != true)
            throw new MaxioNotFoundException("Subscription not found.");
        return sub;
    }

    /// <summary>
    /// True when the shopper owes nothing: no balance on the subscription and no open or processing invoice
    /// of it with an amount due. Never derived from the state alone.
    /// </summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) != 0) return false;
        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Processing })
        {
            var page = 1;
            while (true)
            {
                var r = await CallRaw(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = status,
                    Page = page,
                    PerPage = InvoicePageSize,
                }, cancellationToken: ct));
                foreach (var inv in r.Invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
                }
                if (r.Invoices.Count < InvoicePageSize) break;
                if (++page > InvoicePageCap)
                    throw new BillingException(502, "Could not determine whether the subscription is paid; try again.");
            }
        }
        return true;
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct) => new()
    {
        Id = sub.Id ?? 0,
        State = StateOf(sub),
        PlanHandle = sub.Product?.Handle,
        PlanName = sub.Product?.Name,
        Paid = await IsPaidAsync(sub, ct),
        BalanceInCents = sub.BalanceInCents ?? 0,
        CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
        NextBillingAt = sub.NextAssessmentAt,
        AutomaticallyResumeAt = sub.AutomaticallyResumeAt,
        CanceledAt = sub.CanceledAt,
    };

    private async Task<SubscriptionDto> ReadDtoAsync(long id, CancellationToken ct) =>
        await ToDtoAsync(await ReadSubscriptionAsync((int)id, ct), ct);

    // ------------------------------------------------------------ feature 3

    public async Task<SubscriptionDto> GetSubscriptionAsync(int id, string username, CancellationToken ct) =>
        await ToDtoAsync(await OwnedAsync(id, username, ct), ct);

    // ------------------------------------------------------------ feature 2: subscribe

    private async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        var reference = CustomerReference(username);
        async Task<long?> Find(CancellationToken c)
        {
            try
            {
                var r = await CallRaw(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c));
                return r.Customer.Id;
            }
            catch (MaxioNotFoundException) { return null; }
        }

        var found = await Find(ct);
        if (found != null) return (int)found.Value;

        var user = await _users.FindByNameAsync(username);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : (username.Contains('@') ? username : username + "@eshop.invalid");
        var first = email.Split('@')[0];

        var (id, _) = await ClaimedAsync($"customer:{reference}",
            async c =>
            {
                try
                {
                    var created = await CallTyped<CustomerResponse, CreateCustomerError>(
                        () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference },
                            },
                        }, cancellationToken: c),
                        e => null);
                    return created.Customer.Id ?? throw new BillingException(502, "Maxio did not return the new customer's id.");
                }
                catch (BillingException ex) when (ex.Status == 422 && !ex.OutcomeUnknown)
                {
                    // Reference taken: the customer exists now. That is what we needed.
                    var again = await Find(c);
                    if (again == null) throw;
                    return again.Value;
                }
            },
            (cid, c) => Task.FromResult((int)cid),
            Find,
            ct);
        return id;
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string username, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedHandleAsync(planHandle, ct);
        var handle = plan.Product.Handle!;
        var customerId = await EnsureCustomerAsync(username, ct);
        var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = $"{CustomerReference(username)}:{handle}";

        async Task<long?> Find(CancellationToken c)
        {
            try
            {
                var r = await CallTyped<SubscriptionResponse, FindSubscriptionError>(
                    () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: c), e => null);
                return r.Subscription?.Id;
            }
            catch (MaxioNotFoundException) { return null; }
        }

        var (dto, created) = await ClaimedAsync($"sub:{reference}",
            async c =>
            {
                var r = await CallTyped<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);
                _log.LogInformation("Subscription {Id} to {Plan} created for {Customer}", r.Subscription?.Id, handle, CustomerReference(username));
                return r.Subscription?.Id ?? throw new BillingException(502, "Maxio did not return the new subscription's id.");
            },
            ReadDtoAsync, Find, ct);
        return (dto, created);
    }

    // ------------------------------------------------------------ status writes (features 4, 5, 6, 10)

    private static BillingException Conflict(string what, Subscription sub) =>
        new(409, $"{what} (the subscription is {StateOf(sub)}).");

    /// <summary>One status write behind a claim, read back as the subscription the caller sees.</summary>
    private async Task<SubscriptionDto> StatusWriteAsync(string op, Subscription before, Func<string, bool> reached,
        Func<CancellationToken, Task> write, CancellationToken ct, string? extraKey = null)
    {
        var id = before.Id!.Value;
        async Task<long?> Reconcile(CancellationToken c)
        {
            var s = await ReadSubscriptionAsync(id, c);
            return reached(StateOf(s)) ? id : null;
        }
        var (dto, _) = await ClaimedAsync($"sub:{id}:{op}{extraKey}:{Ticks(before)}",
            async c =>
            {
                await write(c);
                _log.LogInformation("Subscription {Id}: {Op} done", id, op);
                return id;
            },
            ReadDtoAsync, Reconcile, ct);
        return dto;
    }

    private Task PauseWrite(int id, CancellationToken c) => CallTyped<SubscriptionResponse, PauseSubscriptionError>(
        () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);

    private Task ResumeWrite(int id, CancellationToken c) => CallTyped<SubscriptionResponse, ResumeSubscriptionError>(
        () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);

    private Task CancelWrite(int id, CancellationToken c) => CallTyped<SubscriptionResponse, CancelSubscriptionError>(
        () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        e => null);

    /// <summary>Restart a canceled subscription: continue its period when possible, never forgive what is owed.</summary>
    private Task ReactivateWrite(int id, CancellationToken c) => CallTyped<SubscriptionResponse, ReactivateSubscriptionError>(
        () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
        }, new RequestOptions { MaxRetries = 0 }, c), // moves money: the SDK must not resend it
        e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);

    public async Task<SubscriptionDto> PauseAsync(int id, string username, CancellationToken ct)
    {
        var sub = await OwnedAsync(id, username, ct);
        var state = StateOf(sub);
        if (state == "on_hold") throw new BillingException(409, "The subscription is already paused.");
        if (!IsLive(state)) throw Conflict("Only an active subscription can be paused", sub);
        if (sub.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24) && next > DateTimeOffset.UtcNow.AddHours(-1))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing date.");
        return await StatusWriteAsync("pause", sub, s => s == "on_hold", c => PauseWrite(id, c), ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(int id, string username, CancellationToken ct)
    {
        var sub = await OwnedAsync(id, username, ct);
        var state = StateOf(sub);
        if (state == "canceled") throw new BillingException(409, "The subscription is canceled; restart it instead.");
        if (state != "on_hold") throw Conflict("Only a paused subscription can be resumed", sub);
        return await StatusWriteAsync("resume", sub, IsLive, c => ResumeWrite(id, c), ct);
    }

    public async Task<SubscriptionDto> CancelAsync(int id, string username, CancellationToken ct)
    {
        var sub = await OwnedAsync(id, username, ct);
        var state = StateOf(sub);
        if (state == "canceled") throw new BillingException(409, "The subscription is already canceled.");
        return await StatusWriteAsync("cancel", sub, s => s == "canceled", c => CancelWrite(id, c), ct);
    }

    public async Task<SubscriptionDto> RestartAsync(int id, string username, CancellationToken ct)
    {
        var sub = await OwnedAsync(id, username, ct);
        var state = StateOf(sub);
        if (state == "on_hold") throw new BillingException(409, "The subscription is paused; resume it instead.");
        if (state != "canceled") throw Conflict("Only a canceled subscription can be restarted", sub);
        var dto = await StatusWriteAsync("restart", sub, IsLive, c => ReactivateWrite(id, c), ct);
        if (!dto.State.Equals("active") && !dto.State.Equals("trialing"))
            throw new BillingException(422, $"Maxio did not restart the subscription (it is {dto.State}).");
        return dto;
    }

    // ------------------------------------------------------------ feature 6: switch plan

    public async Task<SubscriptionDto> SwitchAsync(int id, string username, string? planHandle, CancellationToken ct)
    {
        var sub = await OwnedAsync(id, username, ct);
        var plan = await RequireOfferedHandleAsync(planHandle, ct);
        var target = plan.Product.Handle!;
        var state = StateOf(sub);
        if (string.Equals(sub.Product?.Handle, target, StringComparison.Ordinal) && IsLive(state))
            throw new BillingException(409, "The subscription is already on that plan.");

        // Migration only accepts an active or trialing subscription: bring the others there first.
        Func<CancellationToken, Task>? prepare = state switch
        {
            "active" or "trialing" => null,
            "on_hold" => c => ResumeWrite(id, c),
            "canceled" or "unpaid" or "trial_ended" => c => ReactivateWrite(id, c),
            _ => throw Conflict("The subscription cannot be switched in this state", sub),
        };

        async Task<long?> Reconcile(CancellationToken c)
        {
            var s = await ReadSubscriptionAsync(id, c);
            return s.Product?.Handle == target && IsLive(StateOf(s)) ? id : null;
        }

        var (dto, _) = await ClaimedAsync($"sub:{id}:switch:{target}:{Ticks(sub)}",
            async c =>
            {
                if (prepare != null) await prepare(c);
                await CallTyped<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = target },
                        },
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);
                _log.LogInformation("Subscription {Id} switched to {Plan}", id, target);
                return (long)id;
            },
            async (sid, c) =>
            {
                var after = await ReadSubscriptionAsync((int)sid, c);
                if (after.Product?.Handle != target)
                    throw new BillingException(502, "Maxio did not put the subscription on the new plan.");
                var d = await ToDtoAsync(after, c);
                if (!string.Equals(StateOf(sub), "active") && !string.Equals(StateOf(sub), "trialing"))
                    d.Warnings.Add("The subscription was " + StateOf(sub) + " and has been brought back to active to switch plans.");
                return d;
            },
            Reconcile, ct);
        return dto;
    }
}
