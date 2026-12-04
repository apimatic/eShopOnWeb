using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string Brand);

public record SubscriptionPlanDto(int Id, string Handle, string Name, decimal MonthlyPrice);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId,
    string? State,
    SubscriptionPlanDto? Plan,
    bool Paid,
    decimal BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(int? ComponentId, string? ComponentHandle, string? ComponentName, string? UnitName, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record UsageForDayResponse(int SubscriptionId, string Date, IReadOnlyList<UsageEntryDto> Usages, bool Truncated);

/// <summary>Everything a shopper can do with their own subscriptions.</summary>
public class BillingService
{
    private const int InvoicePerPage = 200;
    private const int InvoiceMaxPages = 10;
    private const int UsagePerPage = 200;
    private const int UsageMaxPages = 25;

    private readonly MaxioGateway _gateway;
    private readonly PlanCatalog _plans;
    private readonly MaxioClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;

    public BillingService(MaxioGateway gateway, PlanCatalog plans, MaxioClaimStore claims, UserManager<ApplicationUser> users)
    {
        _gateway = gateway;
        _plans = plans;
        _claims = claims;
        _users = users;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient Client => _gateway.Client;

    // ---- 1. plans ----------------------------------------------------------------------------------------

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var offered = await _plans.ListOfferedAsync(ct);
        return new ListPlansResponse(offered.Plans.Select(ToDto).ToList(), offered.Truncated);
    }

    private static PlanDto ToDto(OfferedPlan p) => new(p.Id, p.Handle, p.Name, p.MonthlyPrice, p.BrandId, p.Brand);

    // ---- 2. subscribe -------------------------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(string username, string planHandle, CancellationToken ct)
    {
        if (planHandle.Length > 100) throw new MaxioException(404, $"Plan '{planHandle[..40]}...' is not offered.");

        // The claim is taken first, so a double submit is stopped before it reaches Maxio at all (it is released when this finishes).
        return _claims.RunClaimedAsync("subscribe", $"{username}:{planHandle}", () => SubscribeClaimedAsync(username, planHandle, ct));
    }

    private async Task<SubscriptionDto> SubscribeClaimedAsync(string username, string planHandle, CancellationToken ct)
    {
        var plan = await _plans.RequireOfferedAsync(planHandle, ct);
        int customerId = await EnsureCustomerAsync(username, ct);

        var site = (await _gateway.CallRawAsync(() => Client.Sites.ReadSite(cancellationToken: ct))).Site;
        var collection = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        string reference = Guid.NewGuid().ToString("N");

        var created = await MaxioGateway.SettleAsync<Subscription>(
                async () => (await _gateway.CallAsync<SubscriptionResponse, CreateSubscriptionError>(
                    () => Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collection,
                                Reference = reference,
                            },
                        },
                    }, MaxioGateway.NoRetry, ct),
                    e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null)).Subscription,
                async () =>
                {
                    try
                    {
                        return (await _gateway.CallAsync<SubscriptionResponse, FindSubscriptionError>(
                            () => Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct))).Subscription;
                    }
                    catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
                });

        return await ToDtoAsync(created, ct);
    }

    private async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        async Task<int?> FindAsync()
        {
            try
            {
                var found = await _gateway.CallRawAsync(() => Client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct));
                return found.Customer.Id;
            }
            catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
        }

        if (await FindAsync() is int existing) return existing;

        var user = await _users.FindByNameAsync(username);
        string? email = user?.Email ?? (username.Contains('@') ? username : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new MaxioException(422, "The signed-in user has no email on file, which the billing provider requires.");

        try
        {
            return await _claims.RunClaimedAsync("customer", username, async () =>
            {
                if (await FindAsync() is int again) return again;
                var customer = await MaxioGateway.SettleAsync<Customer>(
                    async () => (await _gateway.CallAsync<CustomerResponse, CreateCustomerError>(
                        () => Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = username,
                                    LastName = username,
                                    Email = email!,
                                    Reference = username,
                                },
                            },
                        }, MaxioGateway.NoRetry, ct),
                        e => e.TryGetCustomerErrorResponse1(out var b) ? "The billing provider refused the customer: " + System.Text.Json.JsonSerializer.Serialize(b.Errors) : null)).Customer,
                    async () => await FindAsync() is int id ? new Customer { Id = id } : null);
                return customer.Id ?? throw new MaxioException(502, "The billing provider returned no customer id.");
            });
        }
        catch (MaxioException ex) when (ex.StatusCode == 409)
        {
            // Another request is creating the same customer right now: use theirs if it has landed.
            if (await FindAsync() is int landed) return landed;
            throw;
        }
    }

    // ---- 3. subscription page ----------------------------------------------------------------------------

    public async Task<SubscriptionDto> GetAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(username, subscriptionId, ct);
        return await ToDtoAsync(sub, ct);
    }

    /// <summary>The subscription, only if it belongs to the signed-in shopper; otherwise 404 (existence is not revealed).</summary>
    public async Task<Subscription> GetOwnedAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var sub = (await ReadAsync(subscriptionId, ct)).Subscription;
        if (!string.Equals(sub.Customer?.Reference, username, StringComparison.Ordinal))
            throw new MaxioException(404, "Subscription not found.");
        return sub;
    }

    private Task<SubscriptionResponse> ReadAsync(int subscriptionId, CancellationToken ct) =>
        _gateway.CallRawAsync(() => Client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct)
    {
        SubscriptionPlanDto? plan = null;
        if (sub.Product is { Id: int pid, Handle: string ph })
            plan = new SubscriptionPlanDto(pid, ph, sub.Product.Name ?? ph, (sub.Product.PriceInCents ?? 0) / 100m);

        bool paid = await IsPaidAsync(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value, plan, paid, sub.BalanceInCents ?? 0,
            sub.CurrentPeriodEndsAt, sub.NextAssessmentAt, sub.CanceledAt);
    }

    /// <summary>True when the shopper owes nothing: no balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        if (sub.Id is not int id) return false;

        for (int page = 1; page <= InvoiceMaxPages; page++)
        {
            var batch = (await _gateway.CallRawAsync(() => Client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = InvoicePerPage },
                cancellationToken: ct))).Invoices;

            foreach (var invoice in batch)
            {
                if (decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (batch.Count < InvoicePerPage) return true;
        }

        return false; // could not see every invoice: do not claim the shopper owes nothing
    }

    // ---- 4/5. pause, resume, cancel, restart -------------------------------------------------------------

    private static bool Is(Subscription sub, SubscriptionState state) => sub.State?.Value == state.Value;

    public async Task<SubscriptionDto> PauseAsync(string username, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(username, id, ct);
        if (Is(sub, SubscriptionState.OnHold)) throw new MaxioException(409, "The subscription is already paused.");
        if (Is(sub, SubscriptionState.Canceled)) throw new MaxioException(409, "A cancelled subscription cannot be paused.");

        var after = await ChangeStateAsync("pause", id, ct,
            () => _gateway.CallAsync<SubscriptionResponse, PauseSubscriptionError>(
                () => Client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, MaxioGateway.NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null),
            s => Is(s, SubscriptionState.OnHold));
        return await ToDtoAsync(after, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string username, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(username, id, ct);
        if (!Is(sub, SubscriptionState.OnHold)) throw new MaxioException(409, "Only a paused subscription can be resumed.");

        var after = await ChangeStateAsync("resume", id, ct,
            () => _gateway.CallAsync<SubscriptionResponse, ResumeSubscriptionError>(
                () => Client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, MaxioGateway.NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null),
            s => !Is(s, SubscriptionState.OnHold));
        return await ToDtoAsync(after, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string username, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(username, id, ct);
        if (Is(sub, SubscriptionState.Canceled)) throw new MaxioException(409, "The subscription is already cancelled.");

        var after = await ChangeStateAsync("cancel", id, ct,
            () => _gateway.CallAsync<SubscriptionResponse, CancelSubscriptionError>(
                () => Client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, MaxioGateway.NoRetry, ct)),
            s => Is(s, SubscriptionState.Canceled));
        return await ToDtoAsync(after, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string username, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(username, id, ct);
        if (!Is(sub, SubscriptionState.Canceled)) throw new MaxioException(409, "Only a cancelled subscription can be restarted.");

        var after = await ChangeStateAsync("restart", id, ct,
            () => _gateway.CallAsync<SubscriptionResponse, ReactivateSubscriptionError>(
                () => Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, MaxioGateway.NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null),
            s => !Is(s, SubscriptionState.Canceled));
        return await ToDtoAsync(after, ct);
    }

    /// <summary>claim -> write -> (settle by re-reading if the connection failed).</summary>
    private Task<Subscription> ChangeStateAsync(string operation, int id, CancellationToken ct,
        Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> landed) =>
        _claims.RunClaimedAsync(operation, id.ToString(CultureInfo.InvariantCulture), () =>
            MaxioGateway.SettleAsync<Subscription>(
                async () => (await write()).Subscription,
                async () =>
                {
                    var current = (await ReadAsync(id, ct)).Subscription;
                    return landed(current) ? current : null;
                }));

    // ---- 6. switch plan ----------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SwitchAsync(string username, int id, string planHandle, CancellationToken ct)
    {
        var plan = await _plans.RequireOfferedAsync(planHandle, ct);
        var sub = await GetOwnedAsync(username, id, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new MaxioException(409, "The subscription is already on that plan.");

        bool active = Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing);

        await _claims.RunClaimedAsync("switch", id.ToString(CultureInfo.InvariantCulture), () =>
            MaxioGateway.SettleAsync<Subscription>(
                async () =>
                {
                    if (active)
                    {
                        return (await _gateway.CallAsync<SubscriptionResponse, MigrateSubscriptionProductError>(
                            () => Client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                                },
                            }, MaxioGateway.NoRetry, ct),
                            e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null)).Subscription;
                    }

                    // A subscription that is not active (cancelled, paused, ...) cannot be migrated: change its product directly.
                    return (await _gateway.CallAsync<SubscriptionResponse, UpdateSubscriptionError>(
                        () => Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                            },
                        }, MaxioGateway.NoRetry, ct),
                        e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null)).Subscription;
                },
                async () => await OnPlanAsync(id, plan.Handle, ct)));

        // Switching puts the shopper on the new plan: confirm from Maxio rather than trust the write's echo.
        var confirmed = await OnPlanAsync(id, plan.Handle, ct)
            ?? throw new MaxioException(502, "The billing provider did not move the subscription to the new plan.");
        return await ToDtoAsync(confirmed, ct);
    }

    private async Task<Subscription?> OnPlanAsync(int id, string handle, CancellationToken ct)
    {
        var current = (await ReadAsync(id, ct)).Subscription;
        return string.Equals(current.Product?.Handle, handle, StringComparison.Ordinal) ? current : null;
    }

    // ---- 7. usage for a day ------------------------------------------------------------------------------

    public async Task<UsageForDayResponse> UsageForDayAsync(string username, int id, DateOnly day, CancellationToken ct)
    {
        await GetOwnedAsync(username, id, ct);

        var components = (await _gateway.CallRawAsync(() => Client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct)))
            .Select(c => c.Component)
            .Where(c => c?.ComponentId != null && c.Kind?.Value == ComponentKind.MeteredComponent.Value)
            .ToList();

        // since_date / until_date are midnight based and until is inclusive: widen the window, then cut the exact day
        // from each record's own created_at (Maxio returns it in the site's own offset).
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var entries = new List<UsageEntryDto>();
        bool truncated = false;
        foreach (var component in components)
        {
            for (int page = 1; page <= UsageMaxPages; page++)
            {
                var batch = await _gateway.CallRawAsync(() => Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(component!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = UsagePerPage,
                }, cancellationToken: ct));

                foreach (var item in batch)
                {
                    var usage = item.Usage;
                    if (usage?.CreatedAt is not DateTimeOffset created) continue;
                    if (DateOnly.FromDateTime(created.DateTime) != day) continue;

                    string? quantity = usage.Quantity == null ? null
                        : usage.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture)
                        : usage.Quantity.TryGetString(out var qs) ? qs : null;
                    entries.Add(new UsageEntryDto(component!.ComponentId, usage.ComponentHandle ?? component.ComponentHandle, component.Name, component.UnitName, quantity, usage.Memo, created));
                }

                if (batch.Count < UsagePerPage) break;
                if (page == UsageMaxPages) truncated = true;
            }
        }

        return new UsageForDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, truncated);
    }
}
